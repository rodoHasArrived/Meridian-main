"""buildctl fixtures / defects: find synthetic fixtures and reproduce pinned financial defects.

Each test builds a small synthetic repository so results do not depend on today's tree. A
final smoke check runs against the real repository to keep the parser honest about the
KnownDefect conventions in use.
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
MODULE = REPO_ROOT / "build/python/cli/fixture_index.py"
spec = importlib.util.spec_from_file_location("fixture_index", MODULE)
index = importlib.util.module_from_spec(spec)
sys.modules["fixture_index"] = index  # dataclasses resolve annotations through sys.modules
spec.loader.exec_module(index)

CSHARP_DEFECT = '''using Xunit;

namespace Synthetic.Ledger.Tests;

public sealed class AccrualCharacterizationTests
{
    [Fact]
    [Trait("Category", "KnownDefect")]
    public void Thirty360_CurrentBehavior_AccruesCalendarDays_ACC_DEF_001()
    {
        // TARGET: a 30/360 month accrues 30/360 of a year; 31 January adds 0.00.
        // The pin stays until the formula v2 lane lands.
        var scenario = Load("thirty360-january-accrual");
        // CURRENT defective behavior: 31 x 166.67 = 5,166.77.
    }

    [Fact]
    public void Untagged_Test_Is_Not_A_Defect_ACC_DEF_999() { }
}

[Trait("Category", "KnownDefect")]
public sealed class ClassLevelDefectTests
{
    [Theory]
    [InlineData(1)]
    public async Task Dividend_MissingPriorBar_CurrentBehavior_Unadjusted_CA_DEF_004(int x)
    {
        // TARGET: degrade explicitly with a warning.
    }

    private static void Helper() { }
}
'''

FSHARP_DEFECT = '''module Synthetic.Tests.Schedules

open Xunit

[<Fact>]
[<Trait("Category", "KnownDefect")>]
let ``SCH-DEF-042 month end anchor drifts`` () =
    // TARGET: dates stay on the month end.
    ()

[<Fact>]
let ``ordinary test`` () = ()
'''

REGISTRY = '''# Known defects

| ID | Location | Current | Target | Owner | Pinned by |
|----|----------|---------|--------|-------|-----------|
| ACC-DEF-001 | `src/Synthetic/Accrual.cs` (`DailyFraction`) | 5,166.77 | 5,000.00 for January | 11 | `AccrualCharacterizationTests` |
| SCH-DEF-042 (resolved) | `src/Synthetic/Schedule.fs` | drift | anchored | 3 | F# |
'''


def write(root: Path, relative: str, content: str) -> None:
    path = root / relative
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(content, encoding="utf-8")


class SyntheticRepository(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        index._FIXTURE_NAME_CACHE.clear()
        write(self.root, "tests/fixtures/accruals/README.md", "# Day-count accrual scenarios\n\nSynthetic loans.\n")
        write(self.root, "tests/fixtures/accruals/golden/thirty360-january-accrual.json",
              json.dumps({"description": "30/360 loan accruing through January", "principal": 1000000}))
        write(self.root, "tests/fixtures/accruals/golden/KNOWN-DEFECTS.md", REGISTRY)
        write(self.root, "tests/fixtures/orphans/unused-orphan-scenario.json", '{"name": "nobody reads me"}')
        write(self.root, "tests/fixtures/loose.json", "{}")
        write(self.root, "tests/Synthetic.Ledger.Tests/Synthetic.Ledger.Tests.csproj", "<Project />")
        write(self.root, "tests/Synthetic.Ledger.Tests/AccrualCharacterizationTests.cs", CSHARP_DEFECT)
        write(self.root, "tests/Synthetic.FSharp.Tests/Synthetic.FSharp.Tests.fsproj", "<Project />")
        write(self.root, "tests/Synthetic.FSharp.Tests/Schedules.fs", FSHARP_DEFECT)
        write(self.root, "tests/Synthetic.Ledger.Tests/Fixtures/ledger-break-sample.csv", "account,amount\n")
        write(self.root, "tests/Synthetic.Ledger.Tests/PathCombineReader.cs",
              'var p = Path.Combine(root, "fixtures", "accruals");\n')
        write(self.root, "tests/Synthetic.Ledger.Tests/bin/Release/fixtures/copied.json", "{}")
        write(self.root, "src/Synthetic/node_modules/pkg/fixtures/vendor.json", "{}")

    def fixtures(self, *terms: str, json_output: bool = True):
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            code = index.cmd_fixtures(argparse.Namespace(terms=list(terms), json=json_output, verbose=False), self.root)
        return code, (json.loads(out.getvalue()) if json_output else out.getvalue())

    def defects(self, query=None, run=False, json_output=False):
        out, err = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            code = index.cmd_defects(argparse.Namespace(query=query, json=json_output, run=run), self.root)
        return code, out.getvalue(), err.getvalue()


class FixtureSearchTests(SyntheticRepository):
    def test_lists_sets_and_skips_build_outputs_and_vendor_folders(self):
        code, sets = self.fixtures()
        self.assertEqual(code, 0)
        paths = [s["path"] for s in sets]
        self.assertIn("tests/fixtures/accruals", paths)
        self.assertIn("tests/fixtures/orphans", paths)
        self.assertIn("tests/fixtures", paths)  # loose files at the root form their own set
        self.assertIn("tests/Synthetic.Ledger.Tests/Fixtures", paths)
        self.assertFalse(any("bin/" in p or "node_modules" in p for p in paths))

    def test_search_ranks_by_content_and_reports_readers(self):
        code, sets = self.fixtures("accrual", "30/360")
        self.assertEqual(code, 0)
        self.assertEqual(sets[0]["path"], "tests/fixtures/accruals")
        self.assertEqual(sets[0]["readme"], "Day-count accrual scenarios")
        self.assertIn("30/360 loan accruing through January", sets[0]["descriptions"])
        readers = sets[0]["consumers"]
        self.assertIn("tests/Synthetic.Ledger.Tests/AccrualCharacterizationTests.cs", readers)  # Load("stem")
        self.assertIn("tests/Synthetic.Ledger.Tests/PathCombineReader.cs", readers)  # Path.Combine segments

    def test_every_term_must_match_and_no_match_exits_nonzero(self):
        code, sets = self.fixtures("accrual", "no-such-term")
        self.assertEqual((code, sets), (1, []))
        code, text = self.fixtures("no-such-term", json_output=False)
        self.assertEqual(code, 1)
        self.assertIn("No fixture set matches", text)

    def test_fast_filter_never_hides_a_reader(self):
        """The filter in front of the exact matching may keep too many files, never too few."""
        write(self.root, "tests/fixtures/accruals/golden/accepted.json", "{}")
        readers = {
            "Quoted.cs": 'Load("thirty360-january-accrual");',
            "Extension.cs": 'Load("thirty360-january-accrual.json");',
            "SecondExtension.cs": 'Load("accepted.json.bak");',
            "Version.cs": 'Load("thirty360-january-accrual.v2");',
            "Windows.cs": 'Load("tests\\\\fixtures\\\\accruals\\\\x");',
            "Verbatim.cs": 'Load(@"tests\\fixtures\\accruals\\x");',
            "Slash.py": "p = 'tests/fixtures/accruals'",
            "Unicode.cs": '// \u201cthirty360-january-accrual\u201d \u2014accepted.json',
            "Combine.cs": 'Path.Combine("fixtures", root, "accruals");',
        }
        for name, content in readers.items():
            write(self.root, f"tests/Readers/{name}", content + "\n")
        write(self.root, "tests/Readers/Unrelated.cs", "var accruals = fixtures.Count;\n")
        with mock.patch.object(index, "_may_name_a_fixture", return_value=lambda data: True):
            _, exact = self.fixtures()
        _, filtered = self.fixtures()
        self.assertEqual(filtered, exact)
        found = {Path(reader).name for item in filtered for reader in item["consumers"]}
        self.assertLessEqual(set(readers), found)
        self.assertNotIn("Unrelated.cs", found)

    def test_unread_fixture_is_reported_honestly(self):
        _, text = self.fixtures("orphan", json_output=False)
        self.assertIn("no literal reference found", text)

    def test_read_only(self):
        before = sorted(p.relative_to(self.root).as_posix() for p in self.root.rglob("*"))
        self.fixtures()
        self.defects()
        self.assertEqual(before, sorted(p.relative_to(self.root).as_posix() for p in self.root.rglob("*")))


class KnownDefectTests(SyntheticRepository):
    """Fixture H: a pinned synthetic calculation defect is found, explained, and runnable."""

    def test_finds_method_and_class_level_pins_in_csharp_and_fsharp(self):
        code, out, _ = self.defects(json_output=True)
        self.assertEqual(code, 0)
        found = {tuple(d["ids"]): d for d in json.loads(out)}
        self.assertEqual(set(found), {("ACC-DEF-001",), ("CA-DEF-004",), ("SCH-DEF-042",)})
        accrual = found[("ACC-DEF-001",)]
        self.assertEqual(accrual["test"], "Synthetic.Ledger.Tests.AccrualCharacterizationTests."
                                          "Thirty360_CurrentBehavior_AccruesCalendarDays_ACC_DEF_001")
        self.assertEqual(accrual["project"], "tests/Synthetic.Ledger.Tests/Synthetic.Ledger.Tests.csproj")
        self.assertTrue(accrual["target"].startswith("TARGET: a 30/360 month accrues"))
        self.assertIn("formula v2 lane", accrual["target"])
        self.assertNotIn("CURRENT", accrual["target"])
        self.assertEqual(accrual["fixtures"], ["thirty360-january-accrual"])
        self.assertEqual(accrual["registry"]["target"], "5,000.00 for January")
        self.assertIn("--filter 'FullyQualifiedName~Synthetic.Ledger.Tests.AccrualCharacterizationTests.", accrual["command"])
        fsharp = found[("SCH-DEF-042",)]
        self.assertEqual(fsharp["language"], "fsharp")
        self.assertTrue(fsharp["registry"]["resolved"])
        self.assertIn("'DisplayName~SCH-DEF-042 month end anchor drifts'", fsharp["command"])

    def test_query_by_id_accepts_underscores_and_unknown_id_fails(self):
        code, out, _ = self.defects("acc_def_001")
        self.assertEqual(code, 0)
        self.assertIn("ACC-DEF-001", out)
        self.assertIn("fixture:  thirty360-january-accrual", out)
        code, out, _ = self.defects("ZZZ-DEF-000")
        self.assertEqual(code, 1)
        self.assertIn("No KnownDefect test matches", out)

    def test_run_executes_buildctl_test_with_exact_filter(self):
        with mock.patch.object(index.subprocess, "run",
                               return_value=subprocess.CompletedProcess([], 0)) as runner:
            code, out, _ = self.defects("ACC-DEF-001", run=True)
        self.assertEqual(code, 0)
        command = runner.call_args.args[0]
        self.assertEqual(command[2:5], ["test", "--project", "tests/Synthetic.Ledger.Tests/Synthetic.Ledger.Tests.csproj"])
        self.assertEqual(command[5:], ["--filter", "FullyQualifiedName~Synthetic.Ledger.Tests.AccrualCharacterizationTests."
                                                   "Thirty360_CurrentBehavior_AccruesCalendarDays_ACC_DEF_001"])

    def test_run_refuses_selection_spanning_projects(self):
        with mock.patch.object(index.subprocess, "run") as runner:
            code, _, err = self.defects(None, run=True)
        self.assertEqual(code, 64)
        self.assertIn("one test project", err)
        runner.assert_not_called()


class RealRepositoryTests(unittest.TestCase):
    def test_registry_pins_in_this_repository_are_discoverable(self):
        index._FIXTURE_NAME_CACHE.clear()
        defects = index.collect_known_defects(REPO_ROOT)
        ids = {i for d in defects for i in d.ids}
        self.assertTrue(defects, "expected Category=KnownDefect characterization tests")
        self.assertTrue(all(d.project for d in defects), [d.file for d in defects if not d.project])
        registry_ids = set(index._registry(REPO_ROOT))
        self.assertTrue(registry_ids, "expected KNOWN-DEFECTS.md registries")
        self.assertTrue(ids & registry_ids)

    def test_cli_wiring(self):
        result = subprocess.run([sys.executable, str(REPO_ROOT / "build/python/cli/buildctl.py"), "defects", "--help"],
                                capture_output=True, text=True, timeout=60, check=False)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("--run", result.stdout)


if __name__ == "__main__":
    unittest.main()
