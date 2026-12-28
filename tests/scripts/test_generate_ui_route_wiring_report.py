#!/usr/bin/env python3
"""Regression tests for the UI route wiring report.

The analyzer's value depends entirely on resolving both sides correctly: a missed
`MapGroup` prefix invents routes that no server ever exposes, and a missed call
site reports a wired route as dead work. Each test below pins one resolution rule
that a real endpoint or registry file in this repository depends on.
"""

from __future__ import annotations

import importlib.util
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

# Lives in tests/scripts rather than beside the generator: only this directory is
# discovered by build/scripts/ci/run-script-tests.py, so a suite anywhere else runs
# in no CI lane at all.
ROOT = Path(__file__).resolve().parents[2]
SCRIPTS = ROOT / "build" / "scripts" / "docs"
MODULE_PATH = SCRIPTS / "generate-ui-route-wiring-report.py"

if str(SCRIPTS) not in sys.path:
    sys.path.insert(0, str(SCRIPTS))

spec = importlib.util.spec_from_file_location("generate_ui_route_wiring_report", MODULE_PATH)
assert spec is not None and spec.loader is not None
wiring = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = wiring
spec.loader.exec_module(wiring)


class SourceDiscoveryTests(unittest.TestCase):
    def test_generated_and_dependency_sources_do_not_enter_the_route_inventory(self) -> None:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
            root = Path(directory)
            authored = root / "App" / "Routes.cs"
            authored.parent.mkdir()
            authored.write_text('class Routes { public const string Kept = "/kept"; }', encoding="utf-8")
            for excluded in ("bin", "obj", "node_modules"):
                generated = root / "App" / excluded / "Nested" / "Routes.cs"
                generated.parent.mkdir(parents=True)
                generated.write_text('class Generated { public const string Ignored = "/ignored"; }', encoding="utf-8")
            with mock.patch.object(wiring, "SRC_ROOT", root):
                self.assertEqual([authored], list(wiring.source_files(root, {".cs"})))
                constants = wiring.load_route_constants()
            self.assertEqual("/kept", constants["Routes.Kept"])
            self.assertNotIn("Ignored", constants)


class TemporarySourceTree(unittest.TestCase):
    def setUp(self) -> None:
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory(ignore_cleanup_errors=True)))
        self.source = self.root / "src"
        self.dashboard = self.source / "Meridian.Ui/dashboard/src"
        self.wpf = self.source / "Meridian.Wpf"
        self.enterContext(mock.patch.multiple(
            wiring, REPO_ROOT=self.root, SRC_ROOT=self.source,
            DASHBOARD_ROOT=self.dashboard, WPF_ROOT=self.wpf,
        ))

    def write_source(self, path: Path, text: str) -> None:
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8")


class SourceTraversalTests(TemporarySourceTree):
    def test_backend_inventory_prunes_dependencies_builds_and_caches_before_descent(self) -> None:
        project = self.source / "Meridian.Ui"
        self.write_source(
            project / "Endpoints/Nested/RealEndpoints.cs",
            'class UiApiRoutes { public const string Real = "/api/real"; }\n'
            'app.MapGet(UiApiRoutes.Real, () => "ready");\n',
        )
        excluded = {"node_modules", "bin", "obj", "dist", ".git", "__pycache__", "coverage"}
        for name in excluded:
            self.write_source(
                project / name / "nested/FakeEndpoints.cs",
                'class FakeRoutes { public const string Fake = "/api/fake"; }\n'
                'app.MapGet(FakeRoutes.Fake, () => "fake");\n',
            )

        scandir = os.scandir

        def reject_excluded_descent(path: str | Path):
            parts = Path(path).relative_to(self.source).parts
            self.assertFalse(excluded.intersection(parts), f"Traversed excluded directory: {path}")
            return scandir(path)

        with mock.patch.object(wiring.os, "scandir", side_effect=reject_excluded_descent):
            constants = wiring.load_route_constants()
            routes, unresolved = wiring.collect_backend_routes(constants)

        self.assertEqual({"Real": "/api/real", "UiApiRoutes.Real": "/api/real"}, constants)
        self.assertEqual(["/api/real"], [route["path"] for route in routes])
        self.assertEqual([], unresolved)

    def test_workstation_call_sites_ignore_dependency_and_build_mirrors(self) -> None:
        self.write_source(
            self.dashboard / "screens/Nested/RealScreen.tsx", 'fetch("/api/real");\n',
        )
        self.write_source(
            self.wpf / "Services/Nested/RealClient.cs", 'GetAsync("/api/real");\n',
        )
        for root in (self.dashboard, self.wpf):
            for name in ("node_modules", "bin", "obj", "dist", "coverage"):
                self.write_source(root / name / "Mirror.tsx", 'fetch("/api/fake");\n')
                self.write_source(root / name / "Mirror.cs", 'GetAsync("/api/fake");\n')

        browser_files = wiring.dashboard_files()
        self.assertEqual([self.dashboard / "screens/Nested/RealScreen.tsx"],
                         [path for path, _ in browser_files])
        self.assertEqual({"/api/real"}, wiring.collect_called_paths(browser_files, {}, {}))
        self.assertEqual({"/api/real"}, wiring.collect_wpf_paths({}))


class DashboardCallSiteTests(TemporarySourceTree):
    """A small dashboard whose modules use the idioms the real one does."""

    GENERATED = {
        "LoanActivate": "/api/loans/{loanId:guid}/activate",
        "LoanHistory": "/api/loans/{loanId:guid}/history",
        "SyncRuns": "/api/financial-sync/runs",
        "StageCsv": "/api/stages/{stageId}/lots.csv",
        "StageXlsx": "/api/stages/{stageId}/lots.xlsx",
        "GovernedRun": "/api/reporting/runs/{runId}",
        "Exposure": "/api/portfolio/exposure",
    }

    def states(self, modules: dict[str, str]) -> dict[str, str]:
        for name, text in modules.items():
            self.write_source(self.dashboard / name, text)
        symbols = wiring.build_registry_symbols(self.GENERATED)
        files = wiring.dashboard_files()
        in_use, unused = wiring.split_unused_exports(
            [(f, s) for f, s in files if not wiring.is_registry_module(f)])
        called = [wiring.collect_called_paths(group, self.GENERATED, symbols) for group in (
            in_use, [(f, s) for f, s in files if wiring.is_registry_module(f)], unused)]
        paths = [*self.GENERATED.values(), "/api/portfolio/symbols/{symbol}/exposure", "/api/loans/"]
        inventory = [{"path": path, "method": "GET", "files": ["A.cs"], "obsolete_reason": None} for path in paths]
        classified = wiring.classify(inventory, called[0], called[1], set(), set(), called_by_unused_exports=called[2])
        return {route["path"]: route["state"] for route in classified}

    def test_a_constant_passed_through_a_local_wrapper_counts_only_while_the_client_function_is_used(self) -> None:
        states = self.states({
            "lib/api/loans.api.ts": (
                'import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";\n'
                'const forLoan = (route: string, id: string) => route.replace("{loanId:guid}", id);\n'
                "export const activateLoan = (id: string) =>\n  command(forLoan(UI_API_ROUTES.LoanActivate, id));\n"
                "export const getLoanHistory = (id: string) => getJson(forLoan(UI_API_ROUTES.LoanHistory, id));\n"),
            "lib/api.ts": 'export { activateLoan, getLoanHistory } from "./api/loans.api";\n',
            "screens/loans.tsx": 'import { activateLoan } from "@/lib/api";\nactivateLoan(id);\n',
        })

        self.assertEqual("wired", states["/api/loans/{loanId:guid}/activate"])
        self.assertEqual("client-only", states["/api/loans/{loanId:guid}/history"])

    def test_an_export_used_under_another_name_is_in_use_only_while_that_name_is(self) -> None:
        client = {"lib/api/sync.api.ts": (
            "export const syncEndpoints = {\n  runs: () => UI_API_ROUTES.SyncRuns\n};\n"
            "export const getExposure = () => getJson(UI_API_ROUTES.Exposure);\n")}
        renamed = 'import { syncEndpoints as endpoints } from "@/lib/api/sync.api";\n'
        barrel = {"lib/api.ts": 'export { syncEndpoints as runEndpoints } from "./api/sync.api";\n'}
        cases = (
            ("wired", {"screens/sync.tsx": renamed + "getJson(endpoints.runs());\n"}),
            ("client-only", {"screens/sync.tsx": renamed, "screens/other.tsx": "getJson(endpoints.other());\n"}),
            ("wired", {**barrel, "screens/sync.tsx": 'import { runEndpoints } from "@/lib/api";\ngetJson(runEndpoints.runs());\n'}),
            ("client-only", barrel),
        )
        for number, (expected, modules) in enumerate(cases):
            with self.subTest(number):
                for leftover in ("lib/api.ts", "screens/sync.tsx", "screens/other.tsx"):
                    (self.dashboard / leftover).unlink(missing_ok=True)
                states = self.states({**client, **modules})
                self.assertEqual(expected, states["/api/financial-sync/runs"])
                self.assertEqual("client-only", states["/api/portfolio/exposure"])

    def test_aliases_of_the_generated_route_map_are_call_sites(self) -> None:
        for alias in ('import { UI_API_ROUTES as routes } from "@/lib/ui-api-routes.generated";\n',
                      'const routes = UI_API_ROUTES;\n'):
            with self.subTest(alias):
                self.assertEqual("wired", self.states(
                    {"screens/sync.ts": alias + "getJson(routes.SyncRuns);\n"})["/api/financial-sync/runs"])

    def test_registry_helpers_resolve_nested_conditionals_locals_and_named_routes(self) -> None:
        states = self.states({
            "lib/workstation-endpoints.stages.ts": (
                "export function stageExportEndpoint(id: string, kind: Kind): string {\n"
                '  const route = kind === "csv" ? UI_API_ROUTES.StageCsv\n'
                '    : kind === "xlsx" ? UI_API_ROUTES.StageXlsx : UI_API_ROUTES.StageCsv;\n'
                '  return routeWithParam(route, "stageId", id);\n}\n'
                "export function symbolExposureEndpoint(symbol: string): string {\n"
                '  return `${UI_API_ROUTES.Exposure.replace(/\\/exposure$/, "/symbols")}/${pathSegment(symbol, "symbol")}/exposure`;\n}\n'),
            "lib/reporting-governance-routes.ts": (
                "export function governedRunPath(runId: string): string {\n"
                '  return replaceRouteToken(requiredGeneratedRoute("GovernedRun"), "runId", runId);\n}\n'),
            "screens/stages.ts": 'open(stageExportEndpoint(id, "xlsx"), symbolExposureEndpoint(s), governedRunPath(r));\n',
        })

        for path in ("/api/stages/{stageId}/lots.csv", "/api/stages/{stageId}/lots.xlsx",
                     "/api/reporting/runs/{runId}", "/api/portfolio/symbols/{symbol}/exposure"):
            self.assertEqual("wired", states[path], path)

    def test_a_helper_in_a_split_registry_file_is_not_wired_until_something_calls_it(self) -> None:
        helper = {"lib/workstation-endpoints.sync.ts":
                  "export function syncRunsEndpoint(): string {\n  return UI_API_ROUTES.SyncRuns;\n}\n"}

        self.assertEqual("registry-only", self.states(helper)["/api/financial-sync/runs"])
        self.assertEqual("wired", self.states(
            {**helper, "screens/sync.ts": "getJson(syncRunsEndpoint());\n"})["/api/financial-sync/runs"])

    def test_a_deeper_path_does_not_wire_its_parent(self) -> None:
        states = self.states({"screens/loan.ts": "getJson(`/api/loans/${encodeURIComponent(id)}/history${query}`);\n"})

        self.assertEqual("wired", states["/api/loans/{loanId:guid}/history"])
        self.assertEqual("unwired", states["/api/loans/"])

    def test_a_registry_key_does_not_match_a_longer_key_that_starts_with_it(self) -> None:
        states = self.states({
            "lib/workstation-endpoints.ts": (
                "export const SYNC_ENDPOINTS = {\n  runs: UI_API_ROUTES.SyncRuns,\n"
                "  runsExposure: UI_API_ROUTES.Exposure\n} as const;\n"),
            "screens/sync.ts": "getJson(SYNC_ENDPOINTS.runsExposure);\n",
        })

        self.assertEqual("registry-only", states["/api/financial-sync/runs"])
        self.assertEqual("wired", states["/api/portfolio/exposure"])


class NormalizeTests(unittest.TestCase):
    def test_route_parameters_and_query_strings_collapse(self) -> None:
        self.assertEqual(wiring.normalize("/api/loans/{loanId:guid}/fees"), "/api/loans/{}/fees")
        self.assertEqual(wiring.normalize("/api/backfill/status?symbol=SPY"), "/api/backfill/status")
        self.assertEqual(wiring.normalize("/api/status/"), "/api/status")

    def test_unresolved_call_site_segment_stays_distinct_from_a_parameter(self) -> None:
        # A parameter matches only a parameter; an unresolved interpolation may also
        # stand for a literal segment such as `/seek`.
        self.assertEqual(wiring.normalize(f"/api/replay/{{id}}/{wiring.UNKNOWN_SEGMENT}"), "/api/replay/{}/*")


class RouteMatchingTests(unittest.TestCase):
    def test_wildcard_call_site_matches_a_literal_backend_segment(self) -> None:
        called = {"/api/replay/{}/*"}
        index = wiring.index_called(called)
        self.assertTrue(wiring.route_is_called("/api/replay/{}/seek", called, index))

    def test_parameter_does_not_match_an_unrelated_literal(self) -> None:
        called = {"/api/maintenance/schedules/{}"}
        index = wiring.index_called(called)
        self.assertFalse(wiring.route_is_called("/api/maintenance/presets", called, index))


class CommentStrippingTests(unittest.TestCase):
    def test_route_named_in_a_doc_comment_is_not_a_call_site(self) -> None:
        source = '/** Mirrors `/api/maintenance/*`. */\nconst path = "/api/maintenance/status";\n'
        stripped = wiring.strip_comments(source)
        self.assertNotIn("/api/maintenance/*", stripped)
        self.assertIn('"/api/maintenance/status"', stripped)

    def test_line_comments_are_removed_without_shifting_following_code(self) -> None:
        stripped = wiring.strip_comments('// GET /api/status\nconst x = "/api/config";')
        self.assertNotIn("GET /api/status", stripped)
        self.assertIn('"/api/config"', stripped)


class TemplateResolutionTests(unittest.TestCase):
    def test_interpolation_containing_an_object_literal_resolves(self) -> None:
        symbols = {"MAINTENANCE_API_ENDPOINTS.executions": {"/api/maintenance/executions"}}
        resolved = wiring._resolve_ts_expression(
            "`${MAINTENANCE_API_ENDPOINTS.executions}${queryString({ limit })}`", {}, symbols)
        self.assertEqual(resolved, {"/api/maintenance/executions"})

    def test_ternary_helper_resolves_to_both_paths(self) -> None:
        symbols = {"WORKSTATION_API_ENDPOINTS.workflowPresets": {"/api/workstation/workflows/presets"}}
        resolved = wiring._resolve_ts_expression(
            "presetId\n ? `${WORKSTATION_API_ENDPOINTS.workflowPresets}/${pathSegment(presetId, \"presetId\")}`"
            "\n : WORKSTATION_API_ENDPOINTS.workflowPresets",
            {}, symbols)
        self.assertEqual(
            {wiring.normalize(path) for path in resolved},
            {"/api/workstation/workflows/presets", "/api/workstation/workflows/presets/*"})


class RegistryLocalPathTests(unittest.TestCase):
    def test_split_registry_needs_a_caller_outside_of_tests_and_declarations(self) -> None:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as root:
            lib = Path(root) / "lib"
            lib.mkdir()
            (lib / "workstation-endpoints.feature.ts").write_text("""
export const API = {
  runs: UI_API_ROUTES.Runs,
  runsHistory: UI_API_ROUTES.History
};
export function unresolved(path: string): string {
  return path;
}
""", encoding="utf-8")
            (lib / "workstation-endpoints.test.ts").write_text(
                'export const FAKE = {\n  info: "/api/fake"\n};\nread(API.runs);', encoding="utf-8")
            generated = {"Runs": "/api/runs", "History": "/api/history"}
            with mock.patch.object(wiring, "DASHBOARD_ROOT", Path(root)):
                symbols = wiring.build_registry_symbols(generated)
                self.assertNotIn("FAKE.info", symbols)
                self.assertEqual(wiring.unresolved_registry_helpers(symbols),
                                 ["workstation-endpoints.feature.ts::unresolved"])
                app, declared, tests = wiring.collect_dashboard_paths(generated, symbols)
                self.assertFalse(app)
                self.assertEqual(declared, {"/api/runs", "/api/history"})
                self.assertIn("/api/runs", tests)
                (Path(root) / "screen.tsx").write_text("read(API.runsHistory);", encoding="utf-8")
                app, declared, tests = wiring.collect_dashboard_paths(generated, symbols)
                rows = wiring.classify([{"path": path} for path in generated.values()],
                                       app, declared, tests, set())
                self.assertEqual([row["state"] for row in rows], ["registry-only", "wired"])
                self.assertTrue(rows[0]["test_only_reference"])

    def test_reporting_helpers_choose_the_first_known_key_without_guessing_dynamic_names(self) -> None:
        resolve = wiring._resolve_ts_expression
        generated = {"Run": "/api/runs/{id}", "History": "/api/runs/history"}
        self.assertEqual(resolve('replaceRouteToken(requiredGeneratedRoute("Run"), "id", id)',
                                 generated, {}), {generated["Run"]})
        self.assertEqual(resolve('generatedRoute("Missing", "History", "Run")', generated, {}),
                         {generated["History"]})
        self.assertEqual(resolve('generatedRoute("Run") ?? "/api/old"', generated, {}), {generated["Run"]})
        self.assertIsNone(resolve('generatedRoute(choice, "History")', generated, {}))
        self.assertIsNone(resolve('requiredGeneratedRoute("Missing")', generated, {}))

    def test_strategy_template_substitution_preserves_all_reviewed_actions(self) -> None:
        symbols = {"API." + key: {"/api/runs/{id}/" + key} for key in ("run", "scan", "review")}
        body = """
  const template = scan ? API.scan : review ? API.review : API.run;
  const path = template.replace("{id}", pathSegment(id, "id"));
  return path + queryString({ asOf });
"""
        self.assertEqual(wiring._registry_function_routes(body, {}, symbols), set.union(*symbols.values()))
        for expression in ('API.run.replace("run", "scan")',
                           'API.run.replace("{other}", encodeURIComponent(id))'):
            self.assertIsNone(wiring._resolve_ts_expression(expression, {}, symbols))

    def test_security_master_only_substitutes_encoded_route_parameters(self) -> None:
        generated = {"Conflict": "/api/cases/{caseId:guid}/conflicts/{conflictId:guid}"}
        expression = """UI_API_ROUTES.Conflict
          .replace("{caseId:guid}", encodeURIComponent(caseId))
          .replace("{conflictId:guid}", encodeURIComponent(conflictId))"""
        self.assertEqual(wiring._resolve_ts_expression(expression, generated, {}), {generated["Conflict"]})
        self.assertIsNone(wiring._resolve_ts_expression(expression + '.replace("cases", "other")', generated, {}))

    def test_scoped_paths_and_conditional_routes_are_local_to_their_helpers(self) -> None:
        source = """
export function trust(id: string, fund?: string): string {
  const path = routeWithParam(UI_API_ROUTES.Trust, "securityId", id);
  return withReferenceQuery(path, { fundProfileId: fund?.trim() || undefined });
}
export function statement(id: string, resume = false): string {
  const route = resume
    ? UI_API_ROUTES.Resume
    : UI_API_ROUTES.Report;
  return routeWithParam(route, "workflowId", id);
}
export function other(path: string): string {
  return withReferenceQuery(path, {});
}
export function nested(enabled: boolean, fallback: string): string {
  const route = UI_API_ROUTES.Report;
  if (enabled) { const route = fallback; return route; }
  return fallback;
}
export function conditional(enabled: boolean): string {
  if (enabled) { const path = UI_API_ROUTES.Trust; }
  return path;
}
"""
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as root:
            lib = Path(root) / "lib"
            lib.mkdir()
            (lib / "workstation-endpoints.ts").write_text(source, encoding="utf-8")
            generated = {"Trust": "/trust/{securityId}", "Resume": "/resume/{workflowId}",
                         "Report": "/report/{workflowId}"}
            with mock.patch.object(wiring, "DASHBOARD_ROOT", Path(root)):
                symbols = wiring.build_registry_symbols(generated)
                self.assertEqual(symbols["trust"], {generated["Trust"]})
                self.assertEqual(symbols["statement"], {generated["Report"], generated["Resume"]})
                self.assertNotIn("other", symbols)
                self.assertNotIn("conditional", symbols)
                self.assertNotIn("nested", symbols)
                self.assertNotIn("path", symbols)
                self.assertNotIn("route", symbols)


class BackendResolutionTests(unittest.TestCase):
    """Resolution against the repository's own endpoint sources."""

    @classmethod
    def setUpClass(cls) -> None:
        cls.constants = wiring.load_route_constants()
        cls.inventory, cls.unresolved = wiring.collect_backend_routes(cls.constants)
        cls.paths = {route["path"] for route in cls.inventory}

    def test_group_prefixes_are_applied(self) -> None:
        self.assertIn("/api/execution/orders", self.paths)
        self.assertIn("/api/fund-accounts/", self.paths)

    def test_prefix_handed_to_a_helper_through_a_group_parameter_is_applied(self) -> None:
        # FundStructureEndpoints passes `reportingGroup` to the tombstone mapper in
        # another file of the same partial class.
        self.assertIn("/api/fund-structure/reporting/packs", self.paths)
        self.assertNotIn("/packs", self.paths)

    def test_group_variables_are_scoped_to_the_method_that_declares_them(self) -> None:
        # HistoricalEndpoints declares `var group` twice with different prefixes.
        self.assertIn("/api/historical/symbols", self.paths)
        self.assertNotIn("/symbols", self.paths)

    def test_subroute_helpers_do_not_double_the_group_prefix(self) -> None:
        self.assertIn("/api/workstation/family-office/overview", self.paths)
        self.assertNotIn("/api/workstation/api/workstation/family-office/overview", self.paths)

    def test_every_mapped_route_resolves_to_an_absolute_path(self) -> None:
        self.assertTrue(all(route["path"].startswith("/") for route in self.inventory))

    def test_unresolved_route_expressions_stay_within_a_known_ceiling(self) -> None:
        # Growth here means a new route-building idiom the analyzer cannot fold,
        # which silently drops routes from the report.
        self.assertLessEqual(len(self.unresolved), 5, self.unresolved)


class ExclusionTests(unittest.TestCase):
    def test_probes_and_webhooks_carry_a_stated_reason(self) -> None:
        self.assertIsNotNone(wiring.excluded_reason("/healthz"))
        self.assertIsNotNone(
            wiring.excluded_reason("/hooks/reporting/distribution/{transportId}/deliveries/{jobId}/receipts"))

    def test_operator_routes_are_not_excluded(self) -> None:
        self.assertIsNone(wiring.excluded_reason("/api/workstation/family-office/overview"))
        self.assertIsNone(wiring.excluded_reason("/api/maintenance/status"))


class ObsoleteSuppressionTests(unittest.TestCase):
    def test_a_suppressed_region_is_bounded_by_its_restore(self) -> None:
        source = (
            "before\n"
            "#pragma warning disable CS0618 // retained pre-rename contract.\n"
            "inside\n"
            "#pragma warning restore CS0618\n"
            "after\n"
        )
        spans = wiring.obsolete_spans(source)

        self.assertEqual(1, len(spans))
        start, end, note = spans[0]
        self.assertEqual("retained pre-rename contract.", note)
        self.assertLess(start, source.index("inside"))
        self.assertGreater(end, source.index("inside"))
        self.assertLess(end, source.index("after"))

    def test_an_unrestored_suppression_runs_to_the_end_of_the_file(self) -> None:
        spans = wiring.obsolete_spans("#pragma warning disable CS0618\ntail\n")

        self.assertEqual(1, len(spans))
        self.assertEqual("", spans[0][2])

    def test_a_file_without_the_pragma_reports_no_span(self) -> None:
        self.assertEqual([], wiring.obsolete_spans("#pragma warning disable CS8618\nunrelated\n"))

    def test_the_canonical_statement_report_route_is_not_marked_obsolete(self) -> None:
        inventory, _ = wiring.collect_backend_routes(wiring.load_route_constants())
        by_path = {(route["path"], route["method"]): route for route in inventory}

        canonical = by_path[("/api/workstation/reconciliation/statement-reconciliation-report", "POST")]

        self.assertIsNone(canonical["obsolete_reason"])
        self.assertNotIn(("/api/workstation/reconciliation/statement-to-report", "POST"), by_path)


class OtherClientTests(unittest.TestCase):
    """Routes reached by WPF, the shared desktop clients or MCP are not browser-only gaps."""

    def _scan(self, files: dict[str, str]) -> set[str]:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
            root = Path(directory)
            for name, text in files.items():
                (root / name).write_text(text, encoding="utf-8")
            return wiring.collect_csharp_client_paths(root, {"ExecutionSessionTca": "/api/execution/sessions/{sessionId}/tca"})

    def test_relative_mcp_literals_constants_and_interpolations_become_call_sites(self) -> None:
        called = self._scan({"Tools.cs": "\n".join([
            'internal const string Route = "api/portfolio/symbols/{symbol}/exposure";',
            'var path = $"api/ledger/periods/{periodId:D}/{view}";',
            'var tca = UiApiRoutes.ExecutionSessionTca;',
        ])})

        self.assertIn("/api/portfolio/symbols/{}/exposure", called)
        self.assertIn("/api/execution/sessions/{}/tca", called)
        # An interpolated hole may be a literal segment such as a ledger view.
        self.assertTrue(wiring.route_is_called("/api/ledger/periods/{}/trial-balance", called, wiring.index_called(called)))

    def test_a_route_named_only_in_a_csharp_comment_is_not_a_call_site(self) -> None:
        called = self._scan({"Doc.cs": '/// Reads "api/portfolio/exposure".\n// "api/portfolio/aggregate"\nvar x = 1;'})

        self.assertEqual(set(), called)

    def test_served_routes_leave_the_actionable_list_and_name_their_clients(self) -> None:
        inventory = [
            {"path": "/api/portfolio/symbols/{symbol}/exposure", "method": "GET", "files": ["A.cs"], "obsolete_reason": None},
            {"path": "/api/analytics/gaps", "method": "GET", "files": ["B.cs"], "obsolete_reason": None},
            {"path": "/api/options/quotes/{underlyingSymbol}", "method": "GET", "files": ["C.cs"], "obsolete_reason": None},
        ]

        classified = wiring.classify(inventory, set(), set(), set(), set(),
                                     called_by_desktop_services={"/api/analytics/gaps"},
                                     called_by_mcp={"/api/portfolio/symbols/{}/exposure"})
        by_path = {route["path"]: route for route in classified}

        self.assertEqual(["MCP"], wiring.other_clients(by_path["/api/portfolio/symbols/{symbol}/exposure"]))
        self.assertEqual(["desktop services"], wiring.other_clients(by_path["/api/analytics/gaps"]))
        self.assertTrue(all(route["state"] == "unwired" for route in classified))
        self.assertEqual(["/api/options/quotes/{underlyingSymbol}"],
                         [route["path"] for route in wiring.actionable_routes(classified)])
        report = wiring.render_markdown(classified, [], [])
        self.assertIn("| Served by another client only (WPF, desktop services or MCP) | 2 |", report)
        self.assertIn("| GET | `/api/analytics/gaps` | unwired | desktop services |", report)


if __name__ == "__main__":
    unittest.main()
