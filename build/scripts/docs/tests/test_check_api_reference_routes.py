#!/usr/bin/env python3
"""Regression coverage for the api-reference route-loss ratchet."""

from __future__ import annotations

import importlib.util
import sys
import tempfile
import unittest
from pathlib import Path


MODULE_PATH = Path(__file__).resolve().parents[1] / "check-api-reference-routes.py"
SPEC = importlib.util.spec_from_file_location("check_api_reference_routes", MODULE_PATH)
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
    public const string ToleranceProfiles = "/api/reconciliation/tolerance-profiles";
    public const string ToleranceProfileVersion = "/api/reconciliation/tolerance-profiles/{profileId}/versions/{version:int}";
    public const string Unused = "/api/unused";
}
"""

ENDPOINTS = """
group.MapGet(UiApiRoutes.ToleranceProfiles, Handler);
group.MapGet(UiApiRoutes.ToleranceProfileVersion, Handler);
app.MapPost("/api/literal/route", Handler);
"""

FULL_REFERENCE = """
| GET | `/api/reconciliation/tolerance-profiles` | catalog |
| GET | `/api/reconciliation/tolerance-profiles/{profileId}/versions/{version}` | one version |
| POST | `/api/literal/route` | literal |
"""


class CheckApiReferenceRoutesTests(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory()
        self.root = Path(self._tmp.name)
        _write(self.root, check.ROUTES_FILE, ROUTES)
        _write(self.root, "src/Meridian.Ui.Shared/Endpoints/ExampleEndpoints.cs", ENDPOINTS)
        _write(self.root, check.REFERENCE, FULL_REFERENCE)
        check.write_baseline(self.root, check.evaluate(self.root)[1])

    def tearDown(self) -> None:
        self._tmp.cleanup()

    def test_constant_and_literal_routes_are_resolved(self) -> None:
        self.assertEqual(
            check.mapped_routes(self.root),
            {
                "/api/reconciliation/tolerance-profiles",
                "/api/reconciliation/tolerance-profiles/{profileId}/versions/{version}",
                "/api/literal/route",
            },
        )

    def test_unchanged_reference_passes(self) -> None:
        lost, documented, undocumented, _ = check.evaluate(self.root)
        self.assertEqual(lost, [])
        self.assertEqual(len(documented), 3)
        self.assertEqual(undocumented, set())

    def test_dropped_section_is_reported(self) -> None:
        _write(self.root, check.REFERENCE, "| POST | `/api/literal/route` | literal |\n")
        lost, _, _, _ = check.evaluate(self.root)
        self.assertEqual(
            lost,
            [
                "/api/reconciliation/tolerance-profiles",
                "/api/reconciliation/tolerance-profiles/{profileId}/versions/{version}",
            ],
        )
        self.assertEqual(check.main(["--root", str(self.root), "--summary"]), 1)

    def test_longer_route_does_not_document_its_prefix(self) -> None:
        _write(
            self.root,
            check.REFERENCE,
            "`/api/reconciliation/tolerance-profiles/{profileId}/versions/{version}`\n`/api/literal/route`\n",
        )
        lost, _, _, _ = check.evaluate(self.root)
        self.assertEqual(lost, ["/api/reconciliation/tolerance-profiles"])

    def test_route_removed_from_source_is_not_a_finding(self) -> None:
        _write(self.root, "src/Meridian.Ui.Shared/Endpoints/ExampleEndpoints.cs", 'app.MapPost("/api/literal/route", H);\n')
        _write(self.root, check.REFERENCE, "`/api/literal/route`\n")
        lost, _, _, unmapped = check.evaluate(self.root)
        self.assertEqual(lost, [])
        self.assertEqual(len(unmapped), 2)

    def test_new_undocumented_route_is_reported_not_failed(self) -> None:
        _write(
            self.root,
            "src/Meridian.Ui.Shared/Endpoints/More.cs",
            'app.MapGet("/api/new/thing", H);\n',
        )
        lost, _, undocumented, _ = check.evaluate(self.root)
        self.assertEqual(lost, [])
        self.assertEqual(undocumented, {"/api/new/thing"})
        self.assertEqual(check.main(["--root", str(self.root), "--summary"]), 0)


if __name__ == "__main__":
    unittest.main()
