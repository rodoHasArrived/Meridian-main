"""buildctl first-ring: filtered runs of the test classes that name a changed type.

Each case builds a small synthetic repository, so results do not depend on today's tree. One smoke
check reads the real repository to keep the class scanner honest about the conventions in use.
"""

from __future__ import annotations

import argparse
import contextlib
import importlib.util
import io
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

REPO_ROOT = Path(__file__).resolve().parents[2]
CLI = REPO_ROOT / "build/python/cli"
sys.path.insert(0, str(CLI))


def _load(name: str, file: str):
    spec = importlib.util.spec_from_file_location(name, CLI / file)
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


ring = _load("first_ring_under_test", "first_ring.py")
gated = _load("gated_tests_for_first_ring", "gated_tests.py")
plan = _load("validation_plan_for_first_ring", "validation_plan.py")

TEST_PROJECT = '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="xunit" /></ItemGroup></Project>\n'
HELPER_PROJECT = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><IsTestProject>false</IsTestProject></PropertyGroup></Project>\n'

FILES = {
    "src/Synthetic.Ledger/Synthetic.Ledger.csproj": "<Project />\n",
    "src/Synthetic.Ledger/AccrualSchedule.cs": (
        "namespace Synthetic.Ledger;\n\n"
        "public sealed record AccrualSchedule(decimal Notional);\n"
        "public enum Basis { Act360, Thirty360 }\n"  # under eight characters: never searched
        "public sealed class AccrualScheduleBuilder { }\n"),
    "src/Synthetic.Ledger/MoneyAmount.cs": "namespace Synthetic.Ledger;\npublic readonly record struct MoneyAmount(decimal Value);\n",
    "src/Synthetic.Ledger/Nothing.cs": "namespace Synthetic.Ledger;\n// constants only\n",
    "src/Synthetic.Ledger/Orphaned.cs": "namespace Synthetic.Ledger;\npublic sealed class OrphanedCalculator { }\n",
    "src/Synthetic.FSharp/Validation.fs": (
        "namespace Synthetic.FSharp\n\nmodule JournalValidation =\n    let validate x = x\n"),
    "tests/Synthetic.Tests/Synthetic.Tests.csproj": TEST_PROJECT,
    # File-scoped namespace, a fully qualified reference and a nested helper class.
    "tests/Synthetic.Tests/Ledger/AccrualScheduleTests.cs": (
        "namespace Synthetic.Tests.Ledger;\n\n"
        "public sealed class AccrualScheduleTests\n{\n"
        "    [Fact]\n    public void Thirty360() { var s = new Synthetic.Ledger.AccrualSchedule(100m); }\n\n"
        "    [Theory]\n    [InlineData(1)]\n    public void Act360(int days) { }\n\n"
        "    private sealed class Fixture { }\n}\n"),
    # Block namespace and a gated attribute name ending in Fact.
    "tests/Synthetic.Tests/Storage/AccrualStoreTests.cs": (
        "namespace Synthetic.Tests.Storage\n{\n"
        "    public sealed class AccrualStoreTests\n    {\n"
        "        [LedgerDatabaseFact]\n        public void Persists() { _ = typeof(AccrualScheduleBuilder); }\n"
        "    }\n}\n"),
    # Names a type only as part of a longer identifier: not a reference.
    "tests/Synthetic.Tests/Ledger/UnrelatedTests.cs": (
        "namespace Synthetic.Tests.Ledger;\npublic sealed class UnrelatedTests\n{\n"
        "    [Fact]\n    public void Other() { var AccrualScheduleView = 1; }\n}\n"),
    "tests/Synthetic.Tests/Ledger/ChangedOnlyTests.cs": (
        "namespace Synthetic.Tests.Ledger;\npublic sealed class ChangedOnlyTests\n{\n    [Fact]\n    public void A() { }\n}\n"),
    "tests/Synthetic.Tests/bin/Release/Stale.cs": "public sealed class StaleTests { AccrualSchedule s; }\n",
    "tests/Synthetic.FSharp.Tests/Synthetic.FSharp.Tests.fsproj": TEST_PROJECT,
    "tests/Synthetic.FSharp.Tests/JournalValidationTests.fs": (
        "module Synthetic.FSharp.Tests.JournalValidationTests\n\nopen Xunit\n\n"
        "[<Fact>]\nlet ``rejects unbalanced`` () = JournalValidation.validate 1 |> ignore\n"),
    "tests/Synthetic.Wpf.Tests/Synthetic.Wpf.Tests.csproj": TEST_PROJECT,
    "tests/Synthetic.Wpf.Tests/AccrualViewModelTests.cs": (
        "namespace Synthetic.Wpf.Tests;\npublic sealed class AccrualViewModelTests\n{\n"
        "    [Fact]\n    public void Shows() { AccrualSchedule s = null!; }\n}\n"),
    "tests/Synthetic.TestSupport/Synthetic.TestSupport.csproj": HELPER_PROJECT,
    "tests/Synthetic.TestSupport/AccrualFixtures.cs": (
        "namespace Synthetic.TestSupport;\npublic static class AccrualFixtures { public static AccrualSchedule Default => new(1m); }\n"),
}


class SyntheticRepository(unittest.TestCase):
    def setUp(self) -> None:
        temporary = tempfile.TemporaryDirectory(prefix="meridian first ring ", ignore_cleanup_errors=True)
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        for relative, content in FILES.items():
            self.write(relative, content)

    def write(self, relative: str, content: str) -> None:
        path = self.root / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(content, encoding="utf-8")

    def runs(self, *paths: str, **kwargs) -> dict[str, dict]:
        result = ring.first_ring(self.root, list(paths), **kwargs)
        return {run["project"]: run for run in result["runs"]}


class SelectionTests(SyntheticRepository):
    def test_classes_naming_a_changed_type_form_one_filtered_run_per_project(self) -> None:
        result = ring.first_ring(self.root, ["src/Synthetic.Ledger/AccrualSchedule.cs"])
        runs = {run["project"]: run for run in result["runs"]}
        main = runs["tests/Synthetic.Tests/Synthetic.Tests.csproj"]
        self.assertEqual(main["mode"], "filtered")
        self.assertEqual([c["qualified"] for c in main["classes"]],
                         ["Synthetic.Tests.Ledger.AccrualScheduleTests", "Synthetic.Tests.Storage.AccrualStoreTests"])
        self.assertEqual(main["filter"], "FullyQualifiedName~Synthetic.Tests.Ledger.AccrualScheduleTests|"
                                         "FullyQualifiedName~Synthetic.Tests.Storage.AccrualStoreTests")
        self.assertEqual(main["argv"][:5], ["python3", "build/python/cli/buildctl.py", "test", "--project",
                                            "tests/Synthetic.Tests/Synthetic.Tests.csproj"])
        self.assertEqual(main["approxTests"], 3)  # [Fact], [Theory] and [LedgerDatabaseFact]; [InlineData] is not a test
        via = {c["qualified"]: c["via"] for c in main["classes"]}
        self.assertEqual(via["Synthetic.Tests.Ledger.AccrualScheduleTests"], ["AccrualSchedule"])
        self.assertEqual(via["Synthetic.Tests.Storage.AccrualStoreTests"], ["AccrualScheduleBuilder"])

    def test_fully_qualified_references_count_and_longer_identifiers_do_not(self) -> None:
        main = self.runs("src/Synthetic.Ledger/AccrualSchedule.cs")["tests/Synthetic.Tests/Synthetic.Tests.csproj"]
        names = {c["qualified"] for c in main["classes"]}
        self.assertIn("Synthetic.Tests.Ledger.AccrualScheduleTests", names)  # new Synthetic.Ledger.AccrualSchedule(...)
        self.assertNotIn("Synthetic.Tests.Ledger.UnrelatedTests", names)
        self.assertFalse(any("Fixture" in name or "Stale" in name for name in names))

    def test_changed_test_file_is_in_its_own_ring(self) -> None:
        runs = self.runs("tests/Synthetic.Tests/Ledger/ChangedOnlyTests.cs")
        main = runs["tests/Synthetic.Tests/Synthetic.Tests.csproj"]
        self.assertEqual([(c["qualified"], c["via"]) for c in main["classes"]],
                         [("Synthetic.Tests.Ledger.ChangedOnlyTests", ["changed test file"])])

    def test_fsharp_function_modules_and_top_level_test_modules(self) -> None:
        runs = self.runs("src/Synthetic.FSharp/Validation.fs")
        fsharp = runs["tests/Synthetic.FSharp.Tests/Synthetic.FSharp.Tests.fsproj"]
        self.assertEqual(fsharp["filter"], "FullyQualifiedName~Synthetic.FSharp.Tests.JournalValidationTests")
        self.assertEqual(fsharp["approxTests"], 1)

    def test_wpf_runs_keep_the_full_build_flag_and_a_platform_warning(self) -> None:
        result = ring.first_ring(self.root, ["src/Synthetic.Ledger/AccrualSchedule.cs"])
        wpf = next(run for run in result["runs"] if "Wpf" in run["project"])
        self.assertEqual(wpf["argv"][-1], "--full-wpf-build")
        self.assertTrue(any("needs Windows with full WPF compilation" in w for w in result["warnings"]))

    def test_helper_projects_are_reported_not_run(self) -> None:
        result = ring.first_ring(self.root, ["src/Synthetic.Ledger/AccrualSchedule.cs"])
        self.assertNotIn("tests/Synthetic.TestSupport/Synthetic.TestSupport.csproj", {r["project"] for r in result["runs"]})
        self.assertTrue(any(w.startswith("Shared test helper tests/Synthetic.TestSupport/AccrualFixtures.cs")
                            for w in result["warnings"]))

    def test_short_untested_and_typeless_files_are_explicit(self) -> None:
        result = ring.first_ring(self.root, ["src/Synthetic.Ledger/AccrualSchedule.cs",
                                             "src/Synthetic.Ledger/Orphaned.cs", "src/Synthetic.Ledger/Nothing.cs"])
        text = "\n".join(result["warnings"])
        self.assertIn("not searched (they match unrelated code): Basis", text)
        self.assertEqual(result["untestedTypes"], ["OrphanedCalculator"])
        self.assertIn("src/Synthetic.Ledger/Nothing.cs declares no type", text)

    def test_broad_types_are_left_to_project_level_checks(self) -> None:
        for index in range(3):
            self.write(f"tests/Synthetic.Tests/Money/MoneyTests{index}.cs",
                       f"namespace Synthetic.Tests.Money;\npublic sealed class MoneyTests{index} {{ MoneyAmount m; }}\n")
        result = ring.first_ring(self.root, ["src/Synthetic.Ledger/MoneyAmount.cs"], broad_files=2)
        self.assertEqual(result["broadTypes"], ["MoneyAmount"])
        self.assertEqual(result["runs"], [])
        self.assertTrue(any("named by 3 test files" in w for w in result["warnings"]))

    def test_too_many_classes_falls_back_to_the_whole_project_without_dropping_any(self) -> None:
        main = self.runs("src/Synthetic.Ledger/AccrualSchedule.cs", max_classes=1)[
            "tests/Synthetic.Tests/Synthetic.Tests.csproj"]
        self.assertEqual(main["mode"], "whole-project")
        self.assertIsNone(main["filter"])
        self.assertNotIn("--filter", main["argv"])
        self.assertIn("exceed --max-classes 1", main["wholeProjectReason"])

    def test_windows_separators_and_non_code_changes(self) -> None:
        runs = self.runs("src\\Synthetic.Ledger\\AccrualSchedule.cs")
        self.assertIn("tests/Synthetic.Tests/Synthetic.Tests.csproj", runs)
        result = ring.first_ring(self.root, ["docs/guide.md"])
        self.assertEqual(result["runs"], [])
        self.assertTrue(any("does not apply" in w for w in result["warnings"]))
        self.assertTrue(any("No changed paths" in w for w in ring.first_ring(self.root, [])["warnings"]))

    def test_invalid_limits_are_refused(self) -> None:
        with self.assertRaises(ValueError):
            ring.first_ring(self.root, ["src/Synthetic.Ledger/AccrualSchedule.cs"], max_classes=0)


class CompileOwnershipTests(SyntheticRepository):
    """Item manifests that move sources between test projects (StorageCoreTestSources.props pattern)."""

    def setUp(self) -> None:
        super().setUp()
        self.write("tests/Synthetic.Storage.Tests/StorageSources.props",
                   '<Project><ItemGroup><StorageSource Include="$(MSBuildThisFileDirectory)../Synthetic.Tests/Storage/*Store*Tests.cs" '
                   'Exclude="$(MSBuildThisFileDirectory)../Synthetic.Tests/Storage/KeptStoreTests.cs" />'
                   '<StorageSource Remove="$(MSBuildThisFileDirectory)../Synthetic.Tests/Storage/ReturnedStoreTests.cs" />'
                   '</ItemGroup></Project>\n')
        self.write("tests/Synthetic.Tests/Storage/ReturnedStoreTests.cs",
                   "namespace Synthetic.Tests.Storage;\npublic sealed class ReturnedStoreTests { [Fact] public void A() { AccrualScheduleBuilder b; } }\n")
        self.write("tests/Synthetic.Storage.Tests/Synthetic.Storage.Tests.csproj",
                   '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="xunit" /></ItemGroup>'
                   '<Import Project="StorageSources.props" /><ItemGroup>'
                   '<Compile Include="@(StorageSource-&gt;Distinct())" Link="Storage/%(Filename)%(Extension)" />'
                   '</ItemGroup></Project>\n')
        self.write("tests/Synthetic.Tests/Synthetic.Tests.csproj",
                   '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="xunit" /></ItemGroup>'
                   '<Import Project="../Synthetic.Storage.Tests/StorageSources.props" />'
                   '<ItemGroup><Compile Remove="@(StorageSource)" /></ItemGroup></Project>\n')
        self.write("tests/Synthetic.Tests/Storage/KeptStoreTests.cs",
                   "namespace Synthetic.Tests.Storage;\npublic sealed class KeptStoreTests { [Fact] public void A() { AccrualScheduleBuilder b; } }\n")
        self.write("tests/Synthetic.Wpf.Tests/Synthetic.Wpf.Tests.csproj",
                   '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="xunit" />'
                   '<Compile Include="..\\Synthetic.Tests\\Storage\\AccrualStoreTests.cs" Link="Shared/AccrualStoreTests.cs" />'
                   '</ItemGroup></Project>\n')

    def test_directly_changed_returned_file_stays_in_the_main_suite(self) -> None:
        path = "tests/Synthetic.Tests/Storage/ReturnedStoreTests.cs"
        self.assertEqual(list(self.runs(path)), ["tests/Synthetic.Tests/Synthetic.Tests.csproj"])

    def test_moved_sources_are_filtered_in_the_project_that_compiles_them(self) -> None:
        runs = self.runs("src/Synthetic.Ledger/AccrualSchedule.cs")
        main = {c["qualified"] for c in runs["tests/Synthetic.Tests/Synthetic.Tests.csproj"]["classes"]}
        storage = {c["qualified"] for c in runs["tests/Synthetic.Storage.Tests/Synthetic.Storage.Tests.csproj"]["classes"]}
        wpf = {c["qualified"] for c in runs["tests/Synthetic.Wpf.Tests/Synthetic.Wpf.Tests.csproj"]["classes"]}
        self.assertNotIn("Synthetic.Tests.Storage.AccrualStoreTests", main)  # removed by @(StorageSource)
        self.assertIn("Synthetic.Tests.Storage.KeptStoreTests", main)  # excluded from the manifest, so it stays
        self.assertIn("Synthetic.Tests.Storage.ReturnedStoreTests", main)  # a later <StorageSource Remove> keeps it here
        self.assertEqual(storage, {"Synthetic.Tests.Storage.AccrualStoreTests"})
        self.assertIn("Synthetic.Tests.Storage.AccrualStoreTests", wpf)  # explicit linked Compile Include

    def test_ownership_manifests_are_read_from_the_project_files(self) -> None:
        removed, linked, warnings = ring.compile_ownership(self.root)
        self.assertEqual(removed["tests/Synthetic.Tests/Synthetic.Tests.csproj"],
                         {"tests/Synthetic.Tests/Storage/AccrualStoreTests.cs"})
        self.assertEqual(linked["tests/Synthetic.Storage.Tests/Synthetic.Storage.Tests.csproj"],
                         {"tests/Synthetic.Tests/Storage/AccrualStoreTests.cs"})
        self.assertEqual(warnings, [])


class ProfileTests(SyntheticRepository):
    def test_runs_reuse_the_warm_profile_recommend_validation_selects(self) -> None:
        main = self.runs("src/Synthetic.Ledger/AccrualSchedule.cs")["tests/Synthetic.Tests/Synthetic.Tests.csproj"]
        profile = main["argv"][main["argv"].index("--profile") + 1]
        expected = plan.iteration_profile("tests/Synthetic.Tests/Synthetic.Tests.csproj",
                                          plan.profile_build_definitions(self.root))
        self.assertEqual(profile, expected)
        self.assertTrue(profile.startswith("session:checks-Synthetic.Tests-"))

    def test_fresh_requests_isolated_outputs(self) -> None:
        main = self.runs("src/Synthetic.Ledger/AccrualSchedule.cs", fresh=True)["tests/Synthetic.Tests/Synthetic.Tests.csproj"]
        self.assertIn("--fresh", main["argv"])
        self.assertNotIn("--profile", main["argv"])


class CliTests(SyntheticRepository):
    def run_cli(self, *argv: str) -> tuple[int, str, str]:
        parser = argparse.ArgumentParser()
        ring.add_parser(parser.add_subparsers(dest="command"))
        args = parser.parse_args(["first-ring", *argv])
        out, err = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            code = ring.cmd_first_ring(args, self.root)
        return code, out.getvalue(), err.getvalue()

    def test_plan_and_explain_are_read_only(self) -> None:
        before = {p: p.read_bytes() for p in self.root.rglob("*") if p.is_file()}
        code, output, _ = self.run_cli("--changed-file", "src/Synthetic.Ledger/AccrualSchedule.cs", "--explain")
        self.assertEqual(code, 0)
        self.assertIn("2 class(es), ~3 test(s)", output)
        self.assertIn("Synthetic.Tests.Storage.AccrualStoreTests  <- AccrualScheduleBuilder", output)
        self.assertIn("not coverage", output)
        code, output, _ = self.run_cli("--changed-file", "src/Synthetic.Ledger/AccrualSchedule.cs", "--json")
        self.assertEqual(json.loads(output)["schemaVersion"], 1)
        self.assertEqual(before, {p: p.read_bytes() for p in self.root.rglob("*") if p.is_file()})

    def test_path_outside_repository_is_refused(self) -> None:
        code, _, err = self.run_cli("--changed-file", "../outside.cs")
        self.assertEqual(code, 2)
        self.assertIn("first-ring:", err)

    def test_run_executes_each_project_with_this_interpreter_and_stops_at_first_failure(self) -> None:
        calls = []

        def fake_run(argv, cwd, check):
            calls.append(argv)
            return subprocess.CompletedProcess(argv, 1 if len(calls) == 1 else 0)

        with mock.patch.object(ring.subprocess, "run", side_effect=fake_run), \
                mock.patch.object(ring, "_windows", return_value=True):
            code, output, err = self.run_cli("--changed-file", "src/Synthetic.Ledger/AccrualSchedule.cs", "--run")
        self.assertEqual(code, 1)
        self.assertEqual(len(calls), 1)
        self.assertEqual(calls[0][0], sys.executable)
        self.assertEqual(calls[0][1:3], ["build/python/cli/buildctl.py", "test"])
        self.assertIn("1 later project(s) not run", err)
        self.assertNotIn("First ring passed", output)

    def test_run_success_points_at_the_project_level_checks(self) -> None:
        with mock.patch.object(ring.subprocess, "run",
                               side_effect=lambda argv, cwd, check: subprocess.CompletedProcess(argv, 0)) as run, \
                mock.patch.object(ring, "_windows", return_value=True):
            code, output, _ = self.run_cli("--changed-file", "src/Synthetic.Ledger/AccrualSchedule.cs", "--run")
        self.assertEqual(code, 0)
        self.assertEqual(run.call_count, 2)  # Synthetic.Tests and Synthetic.Wpf.Tests
        self.assertIn("First ring passed. This is not the project-level proof", output)

    def test_run_off_windows_reports_wpf_as_not_run_instead_of_passing(self) -> None:
        with mock.patch.object(ring.subprocess, "run",
                               side_effect=lambda argv, cwd, check: subprocess.CompletedProcess(argv, 0)) as run, \
                mock.patch.object(ring, "_windows", return_value=False):
            code, output, _ = self.run_cli("--changed-file", "src/Synthetic.Ledger/AccrualSchedule.cs", "--run")
        self.assertEqual(code, 0)
        self.assertEqual(run.call_count, 1)
        self.assertNotIn("Wpf", " ".join(run.call_args.args[0]))
        self.assertIn("NOT RUN tests/Synthetic.Wpf.Tests/Synthetic.Wpf.Tests.csproj: WPF tests need Windows", output)
        self.assertIn("First ring passed for 1 project(s); NOT RUN on this platform", output)

    def test_run_with_nothing_selected_runs_nothing(self) -> None:
        with mock.patch.object(ring.subprocess, "run") as run:
            code, _, err = self.run_cli("--changed-file", "docs/guide.md", "--run")
        self.assertEqual(code, 0)
        run.assert_not_called()
        self.assertIn("nothing to run", err)


class ConsumerTests(SyntheticRepository):
    def test_recommend_validation_carries_the_first_ring_beside_the_project_checks(self) -> None:
        data = plan.recommend_validation(self.root, ["src/Synthetic.Ledger/AccrualSchedule.cs"])
        projects = {run["project"]: run for run in data["firstRing"]["runs"]}
        self.assertEqual(projects["tests/Synthetic.Tests/Synthetic.Tests.csproj"]["mode"], "filtered")
        self.assertTrue(next(c for c in data["requiredFinalChecks"] if c["id"] == "quality-gate")["required"])
        self.assertIsNone(plan.recommend_validation(self.root, ["docs/guide.md"])["firstRing"])

    def test_fresh_validation_also_isolates_filtered_tests(self) -> None:
        data = plan.recommend_validation(self.root, ["src/Synthetic.Ledger/AccrualSchedule.cs"], fresh=True)
        self.assertTrue(data["firstRing"]["runs"])
        for run in data["firstRing"]["runs"]:
            self.assertIn("--fresh", run["argv"])
            self.assertNotIn("--profile", run["argv"])

    def test_gated_tests_also_see_fully_qualified_references(self) -> None:
        classes = [gated.GatedClass(file="tests/Synthetic.Tests/Ledger/AccrualScheduleTests.cs",
                                    project="tests/Synthetic.Tests/Synthetic.Tests.csproj",
                                    class_name="AccrualScheduleTests", qualified="Synthetic.Tests.Ledger.AccrualScheduleTests",
                                    attribute="LedgerDatabaseFact", kind="database", tests=1, categories=[],
                                    lane=None, variables=[])]
        report = gated.gated_coverage(self.root, ["src/Synthetic.Ledger/AccrualSchedule.cs"], classes)
        self.assertEqual([c["qualified"] for c in report["classes"]], ["Synthetic.Tests.Ledger.AccrualScheduleTests"])


class RepositorySmokeTests(unittest.TestCase):
    def test_scanner_finds_classes_in_the_real_ledger_tests(self) -> None:
        text = (REPO_ROOT / "tests/Meridian.Tests/Ledger/PeriodCloseProjectorTests.cs").read_text(encoding="utf-8")
        self.assertIn("Meridian.Tests.Ledger.PeriodCloseProjectorTests", ring.test_classes(text, ".cs"))


if __name__ == "__main__":
    unittest.main()
