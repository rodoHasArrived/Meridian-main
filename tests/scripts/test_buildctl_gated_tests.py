"""buildctl gated-tests: environment-gated tests that cover a change, their hosted lane, local skips.

Each case builds a small synthetic repository, so results do not depend on today's tree. One
smoke check reads the real repository to keep the attribute parser honest about the conventions
in use; it asserts parser health only, not a repository-wide policy.
"""

from __future__ import annotations

import argparse
import contextlib
import importlib.util
import io
import json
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
    sys.modules[name] = module  # dataclasses resolve annotations through sys.modules
    spec.loader.exec_module(module)
    return module


gated = _load("gated_tests", "gated_tests.py")
plan = _load("validation_plan_for_gated_tests", "validation_plan.py")
readiness = _load("push_readiness_for_gated_tests", "push_readiness.py")

LEDGER_ATTRIBUTE = '''using Xunit;

namespace Synthetic.Tests.Storage;

[AttributeUsage(AttributeTargets.Method)]
public sealed class LedgerDatabaseFactAttribute : FactAttribute
{
    private const string DisableDockerVariable = "MERIDIAN_DISABLE_DOCKER_TESTS";
    private const string ConnectionStringVariable = "MERIDIAN_LEDGER_CONNECTION_STRING";

    public LedgerDatabaseFactAttribute()
    {
        if (!string.IsNullOrWhiteSpace(PostgresTestServer.ResolveExternalConnectionString(ConnectionStringVariable)))
        {
            return;
        }
        if (string.Equals(Environment.GetEnvironmentVariable(DisableDockerVariable), "true", StringComparison.OrdinalIgnoreCase))
        {
            Skip = $"Ledger PostgreSQL tests are skipped because {DisableDockerVariable}=true.";
            return;
        }
        if (!DockerAvailability.IsDockerAvailable())
        {
            Skip = "Ledger PostgreSQL tests are skipped because Docker is unavailable.";
        }
    }
}
'''

# Checks the disable switch before the connection string, like BankingDatabaseFact.
BANKING_ATTRIBUTE = '''namespace Synthetic.Tests.Banking;

public sealed class BankingDatabaseFactAttribute : FactAttribute
{
    private const string DisableDockerVariable = "MERIDIAN_DISABLE_DOCKER_TESTS";
    private const string ConnectionStringVariable = "MERIDIAN_BANKING_CONNECTION_STRING";

    public BankingDatabaseFactAttribute()
    {
        if (string.Equals(Environment.GetEnvironmentVariable(DisableDockerVariable), "true", StringComparison.OrdinalIgnoreCase))
        {
            Skip = "Banking PostgreSQL tests are skipped because MERIDIAN_DISABLE_DOCKER_TESTS=true.";
            return;
        }
        if (!string.IsNullOrWhiteSpace(PostgresTestServer.ResolveExternalConnectionString(ConnectionStringVariable)))
            return;
        if (!DockerAvailability.IsDockerAvailable())
            Skip = "Banking PostgreSQL tests are skipped because Docker is unavailable.";
    }
}
'''

# The attribute body names no variable; a helper class in the same file does.
LENDING_ATTRIBUTE = '''namespace Synthetic.Lending.Tests;

public sealed class LendingDatabaseFactAttribute : FactAttribute
{
    public LendingDatabaseFactAttribute()
    {
        if (LendingDatabaseEnvironment.TryGetSkipReason(out var reason))
        {
            Skip = reason;
        }
    }
}

internal static class LendingDatabaseEnvironment
{
    internal const string ConnectionStringVariable = "MERIDIAN_DIRECT_LENDING_CONNECTION_STRING";
    public static bool TryGetSkipReason(out string? reason)
    {
        reason = PostgresTestServer.ResolveExternalConnectionString(ConnectionStringVariable) is null
            && !DockerAvailability.IsDockerAvailable() ? "Docker is unavailable" : null;
        return reason is not null;
    }
}
'''

OPT_IN_ATTRIBUTE = '''namespace Synthetic.Tests.Integration;

public sealed class PaperOrdersFactAttribute : FactAttribute
{
    public PaperOrdersFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("MERIDIAN_RUN_PAPER_ORDERS") != "1")
            Skip = "Paper orders are opt-in: set MERIDIAN_RUN_PAPER_ORDERS=1.";
    }
}
'''

# A partial class: the Category trait lives on one declaration, the gated tests on another.
JOURNAL_MAIN = '''namespace Synthetic.Tests.Storage;

[Trait("Category", "Integration")]
public sealed partial class JournalStoreTests
{
    [LedgerDatabaseFact]
    public async Task Posts_balanced_journal() { var store = new PostgresJournalStore(); }
}
'''

JOURNAL_PART = '''namespace Synthetic.Tests.Storage;

public sealed partial class JournalStoreTests
{
    [LedgerDatabaseFact]
    public async Task Rejects_unbalanced_journal() { var store = new PostgresJournalStore(); }

    private sealed class NestedHelper
    {
    }

    [LedgerDatabaseFact]
    public async Task Reversal_is_idempotent() { var store = new PostgresJournalStore(); }
}
'''

# Method-level traits; one test has none, so it runs in no hosted lane.
CONFIGURATION_TESTS = '''namespace Synthetic.Tests.Storage;

public sealed class ConfigurationStoreTests
{
    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Saves_revision() { var store = new PostgresConfigurationStore(); }

    [Trait("Category", "Unit")]
    [LedgerDatabaseFact]
    public async Task Loads_revision() { var store = new PostgresConfigurationStore(); }
}
'''

BANKING_TESTS = '''namespace Synthetic.Tests.Banking;

[Trait("Category", "Integration")]
public sealed class BankingStoreTests
{
    [BankingDatabaseFact]
    public void Seeds_bank_transactions() { }
}
'''

LENDING_TESTS = '''namespace Synthetic.Lending.Tests;

[Trait("Category", "Integration")]
public sealed class LoanServicingTests
{
    [LendingDatabaseFact]
    public void Accrues_interest() { var store = new PostgresJournalStore(); }
}
'''

PAPER_TESTS = '''namespace Synthetic.Tests.Integration;

[Trait("Category", "LiveProvider")]
public sealed class PaperOrderTests
{
    [PaperOrdersFact]
    public void Places_and_cancels() { }
}
'''

CONTRACT = '''SUITES = {
    "meridian-integrations": {
        "project": "tests/Synthetic.Tests/Synthetic.Tests.csproj",
        "filter": "Category=Integration&Category!=LiveProvider",
    },
    "lending-integrations": {
        "project": "tests/Synthetic.Lending.Tests/Synthetic.Lending.Tests.csproj",
        "filter": "Category=Integration",
    },
}
'''

STORE_SOURCE = '''namespace Synthetic.Storage;

public sealed class PostgresJournalStore
{
}

internal sealed record JournalRow(string Account);
'''

TRX = '''<?xml version="1.0" encoding="utf-8"?>
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Results>
    <UnitTestResult testName="Synthetic.Unit.Passes" outcome="Passed" />
    <UnitTestResult testName="Synthetic.Unit.Fails" outcome="Failed" />
    <UnitTestResult testName="Synthetic.Storage.JournalStoreTests.Posts" outcome="NotExecuted">
      <Output><ErrorInfo><Message>Ledger PostgreSQL tests are skipped because Docker is unavailable. Start Docker or set MERIDIAN_LEDGER_CONNECTION_STRING.</Message></ErrorInfo></Output>
    </UnitTestResult>
    <UnitTestResult testName="Synthetic.Storage.JournalStoreTests.Reverses" outcome="NotExecuted">
      <Output><ErrorInfo><Message>Ledger PostgreSQL tests are skipped because Docker is unavailable. Start Docker.</Message></ErrorInfo></Output>
    </UnitTestResult>
    <UnitTestResult testName="Synthetic.Dpapi.Protects" outcome="NotExecuted">
      <Output><StdOut>Windows DPAPI is required.</StdOut></Output>
    </UnitTestResult>
  </Results>
</TestRun>
'''


class SyntheticRepository(unittest.TestCase):
    def setUp(self) -> None:
        temporary = tempfile.TemporaryDirectory(prefix="meridian gated tests ", ignore_cleanup_errors=True)
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        files = {
            "tests/Synthetic.Tests/Synthetic.Tests.csproj": "<Project />",
            "tests/Synthetic.Tests/Storage/LedgerDatabaseFactAttribute.cs": LEDGER_ATTRIBUTE,
            "tests/Synthetic.Tests/Storage/JournalStoreTests.cs": JOURNAL_MAIN,
            "tests/Synthetic.Tests/Storage/JournalStoreTests.Reversal.cs": JOURNAL_PART,
            "tests/Synthetic.Tests/Storage/ConfigurationStoreTests.cs": CONFIGURATION_TESTS,
            "tests/Synthetic.Tests/Banking/BankingDatabaseFactAttribute.cs": BANKING_ATTRIBUTE,
            "tests/Synthetic.Tests/Banking/BankingStoreTests.cs": BANKING_TESTS,
            "tests/Synthetic.Tests/Integration/PaperOrdersFactAttribute.cs": OPT_IN_ATTRIBUTE,
            "tests/Synthetic.Tests/Integration/PaperOrderTests.cs": PAPER_TESTS,
            "tests/Synthetic.Lending.Tests/Synthetic.Lending.Tests.csproj": "<Project />",
            "tests/Synthetic.Lending.Tests/LendingDatabaseFactAttribute.cs": LENDING_ATTRIBUTE,
            "tests/Synthetic.Lending.Tests/LoanServicingTests.cs": LENDING_TESTS,
            "tests/Synthetic.Tests/bin/Release/Stale.cs": JOURNAL_MAIN,  # build output is never scanned
            "build/scripts/ci/integration_evidence.py": CONTRACT,
            "src/Synthetic.Storage/PostgresJournalStore.cs": STORE_SOURCE,
            "src/Synthetic.Storage/PostgresConfigurationStore.cs": "public sealed class PostgresConfigurationStore { }\n",
            "src/Synthetic.Storage/Unrelated.cs": "public sealed class UnrelatedPricingHelper { }\n",
        }
        for relative, content in files.items():
            path = self.root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(content, encoding="utf-8")

    def classes(self) -> dict[tuple[str, str], object]:
        return {(c.qualified, c.lane or "-"): c for c in gated.collect_gated_classes(self.root)}


class GatingAttributeTests(SyntheticRepository):
    def test_attributes_are_classified_with_their_gate_variables(self) -> None:
        attributes = {a.name: a for a in gated.collect_gating_attributes(self.root).values()}
        self.assertEqual(attributes["LedgerDatabaseFact"].kind, "database")
        self.assertEqual(attributes["LedgerDatabaseFact"].variables,
                         ["MERIDIAN_LEDGER_CONNECTION_STRING", gated.SHARED_TEST_CONNECTION_VARIABLE])
        self.assertTrue(attributes["LedgerDatabaseFact"].docker)
        self.assertFalse(attributes["LedgerDatabaseFact"].disable_checked_first)
        self.assertTrue(attributes["BankingDatabaseFact"].disable_checked_first)
        self.assertEqual(attributes["PaperOrdersFact"].kind, "opt-in")
        self.assertEqual(attributes["PaperOrdersFact"].variables, ["MERIDIAN_RUN_PAPER_ORDERS"])

    def test_attribute_that_delegates_to_a_same_file_helper_keeps_its_variables(self) -> None:
        attributes = {a.name: a for a in gated.collect_gating_attributes(self.root).values()}
        self.assertEqual(attributes["LendingDatabaseFact"].kind, "database")
        self.assertIn("MERIDIAN_DIRECT_LENDING_CONNECTION_STRING", attributes["LendingDatabaseFact"].variables)


class LaneTests(SyntheticRepository):
    def test_partial_class_traits_merge_so_every_part_is_laned(self) -> None:
        classes = gated.collect_gated_classes(self.root)
        journal = [c for c in classes if c.class_name == "JournalStoreTests"]
        self.assertEqual(sum(c.tests for c in journal), 3)
        self.assertEqual({c.lane for c in journal}, {"meridian-integrations"})
        self.assertEqual({c.qualified for c in journal}, {"Synthetic.Tests.Storage.JournalStoreTests"})

    def test_method_traits_decide_the_lane_per_test(self) -> None:
        classes = self.classes()
        self.assertEqual(classes[("Synthetic.Tests.Storage.ConfigurationStoreTests", "meridian-integrations")].tests, 1)
        unlaned = classes[("Synthetic.Tests.Storage.ConfigurationStoreTests", "-")]
        self.assertEqual((unlaned.tests, unlaned.categories), (1, ["Unit"]))

    def test_live_provider_and_other_projects_follow_the_contract_filters(self) -> None:
        classes = self.classes()
        self.assertIn(("Synthetic.Tests.Integration.PaperOrderTests", "-"), classes)
        self.assertIn(("Synthetic.Lending.Tests.LoanServicingTests", "lending-integrations"), classes)
        self.assertFalse(any("bin/" in c.file for c in classes.values()))

    def test_filter_evaluation_refuses_unsupported_expressions(self) -> None:
        self.assertTrue(gated.filter_selects("Category=Integration&Category!=LiveProvider", ["Integration"]))
        self.assertFalse(gated.filter_selects("Category=Integration&Category!=LiveProvider", ["Integration", "LiveProvider"]))
        self.assertIsNone(gated.filter_selects("FullyQualifiedName~Foo", ["Integration"]))

    def test_missing_or_broken_contract_reports_unknown_lanes_not_unlaned_tests(self) -> None:
        for content in (None, "raise RuntimeError('broken contract')\n"):
            with self.subTest(content=content):
                contract = self.root / gated.CONTRACT
                if content is None:
                    contract.unlink(missing_ok=True)
                else:
                    contract.write_text(content, encoding="utf-8")
                self.assertTrue(all(c.lane is None for c in gated.collect_gated_classes(self.root)))
                report = gated.gated_coverage(self.root, ["src/Synthetic.Storage/PostgresConfigurationStore.cs"])
                self.assertEqual(report["unlaned"], [])
                self.assertTrue(any("could not be read" in w for w in report["warnings"]))


class CoverageTests(SyntheticRepository):
    def test_change_to_a_store_lists_gated_tests_and_an_isolated_rehearsal(self) -> None:
        report = gated.gated_coverage(self.root, ["src/Synthetic.Storage/PostgresJournalStore.cs"])
        names = {(c["qualified"], c["lane"]) for c in report["classes"]}
        self.assertEqual(names, {("Synthetic.Tests.Storage.JournalStoreTests", "meridian-integrations"),
                                 ("Synthetic.Lending.Tests.LoanServicingTests", "lending-integrations")})
        journal = next(c for c in report["classes"] if c["qualified"].endswith("JournalStoreTests"))
        self.assertEqual((journal["tests"], len(journal["files"])), (3, 2))
        rehearsal = next(r for r in report["rehearsals"] if r["suite"] == "meridian-integrations")
        self.assertEqual(rehearsal["argv"][:6], ["python3", "build/python/cli/buildctl.py", "integration-env", "run",
                                                 "--suite", "meridian-integrations"])
        self.assertEqual(rehearsal["argv"][-1], "FullyQualifiedName~Synthetic.Tests.Storage.JournalStoreTests")
        self.assertEqual(rehearsal["localArgv"][2:5], ["test", "--project", "tests/Synthetic.Tests/Synthetic.Tests.csproj"])
        self.assertEqual(report["unlaned"], [])
        self.assertIn("a pass with skips is not proof", report["warnings"][0])

    def test_unlaned_gated_test_that_references_the_change_is_warned(self) -> None:
        report = gated.gated_coverage(self.root, ["src/Synthetic.Storage/PostgresConfigurationStore.cs"])
        self.assertEqual(report["unlaned"], ["Synthetic.Tests.Storage.ConfigurationStoreTests"])
        self.assertTrue(any("no hosted lane runs it" in w for w in report["warnings"]))

    def test_unrelated_change_and_changed_test_file(self) -> None:
        self.assertEqual(gated.gated_coverage(self.root, ["src/Synthetic.Storage/Unrelated.cs"])["classes"], [])
        report = gated.gated_coverage(self.root, ["tests/Synthetic.Tests/Banking/BankingStoreTests.cs"])
        self.assertEqual([c["qualified"] for c in report["classes"]], ["Synthetic.Tests.Banking.BankingStoreTests"])

    def test_windows_separators_are_normalized(self) -> None:
        report = gated.gated_coverage(self.root, ["src\\Synthetic.Storage\\PostgresJournalStore.cs"])
        self.assertTrue(report["classes"])


class LocalAvailabilityTests(unittest.TestCase):
    def local(self, docker=False, **environ):
        return gated.availability(environ=environ, docker=docker)

    def test_connection_string_or_docker_lets_database_tests_run(self) -> None:
        variables = ["MERIDIAN_LEDGER_CONNECTION_STRING", gated.SHARED_TEST_CONNECTION_VARIABLE]
        self.assertFalse(gated.runs_here("database", variables, None, self.local()))
        self.assertTrue(gated.runs_here("database", variables, None,
                                        self.local(**{gated.SHARED_TEST_CONNECTION_VARIABLE: "Host=127.0.0.1"})))
        self.assertTrue(gated.runs_here("database", variables, None, self.local(docker=True)))
        self.assertFalse(gated.runs_here("database", variables, None,
                                         self.local(docker=True, MERIDIAN_DISABLE_DOCKER_TESTS="true")))

    def test_disable_switch_checked_first_wins_over_a_connection_string(self) -> None:
        banking = gated.GatingAttribute("BankingDatabaseFact", "x.cs", "database", ["MERIDIAN_BANKING_CONNECTION_STRING"],
                                        True, False, True, False)
        local = self.local(MERIDIAN_BANKING_CONNECTION_STRING="Host=127.0.0.1", MERIDIAN_DISABLE_DOCKER_TESTS="true")
        self.assertFalse(gated.runs_here("database", banking.variables, banking, local))

    def test_availability_reports_variable_names_never_values(self) -> None:
        secret = "Host=127.0.0.1;Password=synthetic-secret-value"
        local = self.local(MERIDIAN_LEDGER_CONNECTION_STRING=secret, MERIDIAN_EMPTY="  ")
        self.assertEqual(local["setVariables"], ["MERIDIAN_LEDGER_CONNECTION_STRING"])
        self.assertNotIn("synthetic-secret-value", json.dumps(local))


class CommandTests(SyntheticRepository):
    def run_cli(self, *argv: str, environ: dict | None = None) -> tuple[int, str]:
        parser = argparse.ArgumentParser()
        gated.add_parser(parser.add_subparsers(dest="command"))
        args = parser.parse_args(["gated-tests", "--no-docker-probe", *argv])
        output = io.StringIO()
        with mock.patch.dict("os.environ", environ or {}, clear=True), contextlib.redirect_stdout(output):
            code = gated.cmd_gated_tests(args, self.root)
        return code, output.getvalue()

    def test_inventory_shows_local_skips_without_values(self) -> None:
        secret = "Host=127.0.0.1;Password=synthetic-secret-value"
        code, output = self.run_cli(environ={"MERIDIAN_BANKING_CONNECTION_STRING": secret})
        self.assertEqual(code, 0)
        self.assertIn("LedgerDatabaseFact", output)
        self.assertRegex(output, r"BankingDatabaseFact\s+database\s+1\s+1\s+runs")
        self.assertRegex(output, r"LedgerDatabaseFact\s+database\s+5\s+4\s+SKIPS")
        self.assertNotIn("synthetic-secret-value", output)

    def test_changed_file_report_and_json(self) -> None:
        code, output = self.run_cli("--changed-file", "src/Synthetic.Storage/PostgresJournalStore.cs")
        self.assertEqual(code, 0)
        self.assertIn("SKIPS here", output)
        self.assertIn("integration-env run --suite meridian-integrations", output)
        code, output = self.run_cli("--changed-file", "src/Synthetic.Storage/PostgresJournalStore.cs", "--json",
                                    environ={gated.SHARED_TEST_CONNECTION_VARIABLE: "Host=127.0.0.1"})
        report = json.loads(output)
        self.assertTrue(all(item["runsHere"] for item in report["classes"]))

    def test_unlaned_listing(self) -> None:
        code, output = self.run_cli("--unlaned")
        self.assertEqual(code, 0)
        self.assertIn("Synthetic.Tests.Storage.ConfigurationStoreTests", output)
        self.assertNotIn("PaperOrderTests", output)  # opt-in live-provider tests are expected to run nowhere by default

    def test_path_outside_repository_is_refused(self) -> None:
        code, _ = self.run_cli("--changed-file", "../outside.cs")
        self.assertEqual(code, 2)

    def test_files_are_not_modified(self) -> None:
        before = {p: p.read_bytes() for p in self.root.rglob("*") if p.is_file()}
        self.run_cli("--changed-file", "src/Synthetic.Storage/PostgresJournalStore.cs")
        self.run_cli()
        after = {p: p.read_bytes() for p in self.root.rglob("*") if p.is_file()}
        self.assertEqual(before, after)


class ConsumerIntegrationTests(SyntheticRepository):
    def test_recommend_validation_carries_gated_tests_and_warning(self) -> None:
        data = plan.recommend_validation(self.root, ["src/Synthetic.Storage/PostgresJournalStore.cs"])
        self.assertEqual({c["qualified"] for c in data["gatedTests"]["classes"]},
                         {"Synthetic.Tests.Storage.JournalStoreTests", "Synthetic.Lending.Tests.LoanServicingTests"})
        self.assertTrue(any("environment-gated test(s)" in w for w in data["coverageWarnings"]))
        sources = {s["path"] for s in data["sources"]}
        self.assertIn("tests/Synthetic.Tests/Storage/JournalStoreTests.Reversal.cs", sources)
        # Hosted gates stay required whatever the local rehearsal says.
        self.assertTrue(next(c for c in data["requiredFinalChecks"] if c["id"] == "integration-gate")["required"])

    def test_recommend_validation_skips_the_scan_for_non_code_changes(self) -> None:
        data = plan.recommend_validation(self.root, ["docs/guide.md"])
        self.assertIsNone(data["gatedTests"])

    def test_push_readiness_reports_skipped_unlaned_and_available(self) -> None:
        def run(gated_tests, local):
            checks = []
            readiness.gated_check(gated_tests, lambda *a: checks.append(a), local)
            return checks
        classes = [{"qualified": "A", "attribute": "LedgerDatabaseFact", "kind": "database", "tests": 3,
                    "lane": "meridian-integrations", "variables": ["MERIDIAN_LEDGER_CONNECTION_STRING"]}]
        rehearsals = [{"suite": "meridian-integrations", "tests": 3, "argv": ["python3", "buildctl.py", "integration-env", "run"],
                       "localArgv": []}]
        missing = gated.availability(environ={}, docker=False)
        present = gated.availability(environ={"MERIDIAN_LEDGER_CONNECTION_STRING": "Host=127.0.0.1"}, docker=False)
        skipped = run({"classes": classes, "rehearsals": rehearsals, "unlaned": []}, missing)
        self.assertEqual(skipped[0][:2], ("gated-tests", "attention"))
        self.assertIn("integration-env run", skipped[0][3])
        self.assertEqual(run({"classes": classes, "rehearsals": rehearsals, "unlaned": []}, present)[0][1], "info")
        self.assertEqual(run({"classes": classes, "rehearsals": [], "unlaned": ["A"]}, present)[0][1], "attention")
        opt_in = [{**classes[0], "kind": "opt-in"}]
        self.assertEqual(run({"classes": opt_in, "rehearsals": [], "unlaned": []}, missing), [])
        self.assertEqual(run(None, missing), [])


class TrxSummaryTests(unittest.TestCase):
    def test_skips_are_grouped_by_first_sentence_and_database_skips_counted(self) -> None:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temporary:
            directory = Path(temporary) / "nested"
            directory.mkdir()
            (directory / "results.trx").write_text(TRX, encoding="utf-8")
            summary = gated.summarize_trx(Path(temporary))
        self.assertEqual((summary["total"], summary["passed"], summary["failed"], summary["skipped"]), (5, 1, 1, 3))
        self.assertEqual(summary["skipReasons"][0], {
            "reason": "Ledger PostgreSQL tests are skipped because Docker is unavailable.", "count": 2,
            "example": "Synthetic.Storage.JournalStoreTests.Posts"})
        self.assertEqual(summary["skipReasons"][1]["reason"], "Windows DPAPI is required.")
        self.assertEqual(summary["databaseGatedSkipped"], 2)
        rendered = "\n".join(gated.render_trx_summary(summary))
        self.assertIn("2 database-gated test(s) did not run", rendered)
        self.assertIn("dev-db up", rendered)

    def test_missing_or_corrupt_trx_is_not_an_error(self) -> None:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temporary:
            self.assertIsNone(gated.summarize_trx(Path(temporary)))
            (Path(temporary) / "broken.trx").write_text("<TestRun", encoding="utf-8")
            self.assertEqual(gated.summarize_trx(Path(temporary))["total"], 0)


class RealRepositorySmokeTests(unittest.TestCase):
    def test_parser_recognizes_the_repository_gating_attributes(self) -> None:
        attributes = {a.name: a for a in gated.collect_gating_attributes(REPO_ROOT).values()}
        self.assertIn("LedgerDatabaseFact", attributes)
        self.assertIn("MERIDIAN_LEDGER_CONNECTION_STRING", attributes["LedgerDatabaseFact"].variables)
        database = [a for a in attributes.values() if a.kind == "database"]
        self.assertGreaterEqual(len(database), 5)
        classes = gated.collect_gated_classes(REPO_ROOT)
        self.assertTrue(any(c.lane == "meridian-integrations" for c in classes))


if __name__ == "__main__":
    unittest.main()
