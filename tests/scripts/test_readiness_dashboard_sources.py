"""Regression coverage for the removal of the Wave 2 planning redirect."""

import importlib.util
from pathlib import Path
import sys
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[2]
SCRIPTS = ROOT / "build/scripts/docs"
sys.path.insert(0, str(SCRIPTS))


def load_dashboard(name):
    spec = importlib.util.spec_from_file_location(name, SCRIPTS / f"generate-{name}-dashboard.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def checks_by_id(dashboard, root):
    return {check["id"]: check for check in dashboard.build_dashboard(root)["checks"]}


class ReadinessDashboardSourcesTests(unittest.TestCase):
    def test_wave2_checks_follow_current_sources(self):
        checks = checks_by_id(load_dashboard("paper-replay-reliability"), ROOT)
        for check_id, path in (
            ("replay-runbook", "docs/testing/wave2-cockpit-reliability-evidence-runbook.md"),
            ("readiness-procedure", "docs/testing/wave2-cockpit-reliability-evidence-runbook.md"),
            ("acceptance-criteria", "docs/testing/WAVE2_ACCEPTANCE_TESTS.md"),
            ("readiness-contract", "src/Meridian.Ui.Shared/Services/TradingOperatorReadinessService.cs"),
        ):
            with self.subTest(check=check_id):
                self.assertEqual([path], checks[check_id]["matched_paths"])
                self.assertEqual("pass", checks[check_id]["status"])

    def test_pilot_source_checks_leave_missing_acceptance_evidence_as_gap(self):
        dashboard = load_dashboard("pilot-readiness")
        current = checks_by_id(dashboard, ROOT)
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            for check_id in ("readiness-handoff", "readiness-handoff-procedure"):
                for path in current[check_id]["matched_paths"]:
                    target = root / path
                    target.parent.mkdir(parents=True, exist_ok=True)
                    target.write_bytes((ROOT / path).read_bytes())

            checks = checks_by_id(dashboard, root)
            self.assertEqual("pass", checks["readiness-handoff"]["status"])
            self.assertEqual("pass", checks["readiness-handoff-procedure"]["status"])
            self.assertEqual("gap", checks["pilot-acceptance-artifact"]["status"])
            self.assertEqual("gap", checks["kernel-signoff"]["status"])

            procedure = root / "docs/status/evidence/dk1-pilot-parity-runbook.md"
            procedure.write_text("operator sign-off", encoding="utf-8")
            checks = checks_by_id(dashboard, root)
            self.assertEqual("pass", checks["readiness-handoff"]["status"])
            self.assertEqual("gap", checks["readiness-handoff-procedure"]["status"])
            self.assertIn("/api/workstation/trading/readiness", checks["readiness-handoff-procedure"]["missing_terms"])


if __name__ == "__main__":
    unittest.main()
