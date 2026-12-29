#!/usr/bin/env python3
"""Regression coverage for the canonical-doc route citation ratchet."""

from __future__ import annotations

import importlib.util
import sys
import tempfile
import unittest
from pathlib import Path


MODULE_PATH = Path(__file__).resolve().parents[1] / "check-doc-route-citations.py"
SPEC = importlib.util.spec_from_file_location("check_doc_route_citations", MODULE_PATH)
assert SPEC is not None and SPEC.loader is not None
check = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = check
SPEC.loader.exec_module(check)


def _write(root: Path, relative: str, text: str) -> None:
    path = root / relative
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text, encoding="utf-8")


ROUTES = """
public static class UiApiRoutes
{
    public const string ComplianceDecisions = "/api/compliance/approval-requests/{approvalRequestId:guid}/decisions";
    public const string StrategyStatus = "/api/strategies/{strategyId}/status";
    public const string ReportingWorkspace = "/api/workstation/reporting/{reportId}/summary";
    public const string Unmapped = "/api/never/mapped";
}
"""

ENDPOINTS = """
group.MapPost(UiApiRoutes.ComplianceDecisions, Handler);
group.MapGet(UiApiRoutes.StrategyStatus, Handler);
group.MapGet(UiApiRoutes.ReportingWorkspace, Handler);
group.MapGet(UiApiRoutes.StrategyStatus + "/history", Handler);
app.MapGet("/api/providers/{providerName}/verify", Handler);
"""

LOCAL_CONSTANT = """
private const string Route = "/api/ledger/intercompany/rate-fixings";
group.MapGet(Route, Handler);
group.MapPost(Route + "/{fixingId}/approve", Handler);
"""


class CheckDocRouteCitationsTests(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory()
        self.root = Path(self._tmp.name)
        _write(self.root, check.ROUTES_FILE, ROUTES)
        _write(self.root, "src/Meridian.Ui.Shared/Endpoints/ExampleEndpoints.cs", ENDPOINTS)
        _write(self.root, "src/Meridian.Ui.Shared/Endpoints/RateFixingEndpoints.cs", LOCAL_CONSTANT)

    def tearDown(self) -> None:
        self._tmp.cleanup()

    def _doc(self, text: str, relative: str = "docs/operators/guide.md") -> None:
        _write(self.root, relative, text)

    def _new(self) -> list[str]:
        return [finding.route for finding in check.evaluate(self.root, include_declarations=False)[0]]

    def test_mapped_constant_literal_and_local_routes_resolve(self) -> None:
        self._doc(
            "Call `POST /api/compliance/approval-requests/{approvalRequestId}/decisions`,\n"
            "then GET /api/strategies/{strategyId}/status and /api/strategies/{strategyId}/status/history.\n"
            "Fixings: `/api/ledger/intercompany/rate-fixings` and `/api/ledger/intercompany/rate-fixings/{fixingId}/approve`.\n"
        )
        self.assertEqual(self._new(), [])

    def test_renamed_route_is_reported(self) -> None:
        # The December 2026 security backlog still named the pre-rename compliance route.
        self._doc("`POST /api/compliance/approvals/{approvalRequestId}/decision`\n")
        self.assertEqual(self._new(), ["/api/compliance/approvals/{approvalRequestId}/decision"])

    def test_constant_that_is_never_mapped_does_not_count(self) -> None:
        self._doc("`GET /api/never/mapped`\n")
        self.assertEqual(self._new(), ["/api/never/mapped"])

    def test_concrete_values_match_parameter_segments(self) -> None:
        self._doc("`curl https://localhost/api/providers/alpaca/verify?probe=1`\n")
        self.assertEqual(self._new(), [])

    def test_literal_route_family_prefix_resolves(self) -> None:
        self._doc("The `/api/workstation/reporting` family covers the Reporting workspace.\n")
        self.assertEqual(self._new(), [])

    def test_wildcard_segment_cannot_hide_a_stale_route_behind_a_prefix(self) -> None:
        # "/api/strategies/list" must not pass as a prefix of "/api/strategies/{strategyId}/status".
        self._doc("`GET /api/strategies/list`\n")
        self.assertEqual(self._new(), ["/api/strategies/list"])

    def test_wildcards_and_placeholders_are_skipped(self) -> None:
        self._doc("There is no `/api/backtesting/*` family; see `/api/<area>/...` and /api/foo/….\n")
        self.assertEqual(self._new(), [])

    def test_out_of_scope_documents_are_ignored(self) -> None:
        self._doc("`/api/gone`\n", relative="docs/engineering/blueprints/proposal.md")
        self._doc("`/api/gone`\n", relative="docs/reference/generated/listing.md")
        self.assertEqual(self._new(), [])

    def test_baseline_accepts_known_citation_and_reports_resolution(self) -> None:
        self._doc("Renamed in July: `/api/workstation/reconciliation/statement-to-report`.\n")
        findings, _ = check.scan(self.root, include_declarations=False)
        check.write_baseline(self.root, findings)
        new, known, resolved, _ = check.evaluate(self.root, include_declarations=False)
        self.assertEqual((new, len(known), resolved), ([], 1, set()))
        self._doc("No historical routes now.\n")
        _, _, resolved, _ = check.evaluate(self.root, include_declarations=False)
        self.assertEqual(resolved, {"docs/operators/guide.md::/api/workstation/reconciliation/statement-to-report"})

    def _method_findings(self) -> list[str]:
        return [f"{f.method} {f.route}" for f in check.evaluate_methods(self.root, include_declarations=False)[0]]

    def test_inline_and_table_methods_that_are_mapped_pass(self) -> None:
        self._doc(
            "Call `POST /api/compliance/approval-requests/{approvalRequestId}/decisions`.\n"
            "| Method | Route |\n| --- | --- |\n"
            "| `GET` | `/api/strategies/{strategyId}/status` |\n"
            "| GET | `/api/strategies/{strategyId}/status/history` |\n"
            "GET /api/providers/alpaca/verify\n"
        )
        self.assertEqual(self._method_findings(), [])

    def test_route_families_are_not_method_checked_as_their_literal_prefix(self) -> None:
        for suffix in ("/*", "/<name>", "/…", "/..."):
            with self.subTest(suffix=suffix):
                self._doc("POST /api/strategies/{strategyId}/status" + suffix)
                self.assertEqual(self._new(), [])
                self.assertEqual(self._method_findings(), [])

    def test_wrong_inline_method_is_reported(self) -> None:
        # The route exists, so the path check passes; only the method is stale.
        self._doc("Approve with `GET /api/compliance/approval-requests/{approvalRequestId}/decisions`.\n")
        self.assertEqual(self._new(), [])
        self.assertEqual(
            self._method_findings(), ["GET /api/compliance/approval-requests/{approvalRequestId}/decisions"]
        )

    def test_wrong_table_method_is_reported_for_each_listed_method(self) -> None:
        self._doc("| `/api/strategies/{strategyId}/status` | GET, DELETE | Status |\n")
        self.assertEqual(self._method_findings(), ["DELETE /api/strategies/{strategyId}/status"])

    def test_rows_with_several_routes_or_method_cells_are_not_method_checked(self) -> None:
        self._doc(
            "| DELETE | `/api/strategies/{strategyId}/status` and `/api/providers/{providerName}/verify` |\n"
            "| DELETE | PUT | `/api/strategies/{strategyId}/status` |\n"
        )
        self.assertEqual(self._method_findings(), [])

    def test_paths_with_unknown_mapping_methods_are_not_method_checked(self) -> None:
        # Local route constants and non-verb helpers hide the verb from the resolver.
        _write(
            self.root,
            "src/Meridian.Ui.Shared/Endpoints/HelperEndpoints.cs",
            'group.MapGet("/api/loans/{subjectId}/runs", Handler);\n'
            'group.MapRuns("/{subjectId}/runs", "loan");\n',
        )
        self._doc(
            "`DELETE /api/ledger/intercompany/rate-fixings`\n"
            "`POST /api/loans/{subjectId}/runs`\n"
        )
        self.assertEqual(self._method_findings(), [])

    def test_cited_parameter_does_not_match_a_literal_sibling(self) -> None:
        _write(
            self.root,
            "src/Meridian.Ui.Shared/Endpoints/SiblingEndpoints.cs",
            'app.MapPost("/api/orders/{orderId}/cancel", Handler);\n'
            'app.MapGet("/api/orders/latest/cancel", Handler);\n',
        )
        self._doc("`GET /api/orders/{orderId}/cancel`\n")
        self.assertEqual(self._method_findings(), ["GET /api/orders/{orderId}/cancel"])

    def test_inline_wildcard_family_is_not_method_checked_as_a_truncated_prefix(self) -> None:
        # The path check skips family citations; the method check must not check their prefix.
        self._doc(
            "`POST /api/strategies/{strategyId}/status/*`, `DELETE /api/strategies/{strategyId}/status/<x>` "
            "and PUT /api/strategies/{strategyId}/status/...\n"
        )
        self.assertEqual(self._new(), [])
        self.assertEqual(self._method_findings(), [])

    def test_method_baseline_accepts_known_mismatch(self) -> None:
        self._doc("`DELETE /api/strategies/{strategyId}/status`\n")
        findings, _ = check.scan(self.root, include_declarations=False)
        methods, _ = check.scan_methods(self.root, include_declarations=False)
        check.write_baseline(self.root, findings, methods)
        new, known, resolved, _ = check.evaluate_methods(self.root, include_declarations=False)
        self.assertEqual((new, len(known), resolved), ([], 1, set()))

    def test_cli_fails_on_method_mismatch(self) -> None:
        self._doc("`DELETE /api/strategies/{strategyId}/status`\n")
        self.assertEqual(check.main(["--root", str(self.root), "--summary"]), 1)

    def test_cli_exit_codes(self) -> None:
        self._doc("`/api/strategies/list`\n")
        self.assertEqual(check.main(["--root", str(self.root), "--summary"]), 1)
        self.assertEqual(check.main(["--root", str(self.root / "missing")]), 2)


if __name__ == "__main__":
    unittest.main()
