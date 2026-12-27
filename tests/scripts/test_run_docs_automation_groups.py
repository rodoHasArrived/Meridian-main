"""Read-only documentation checks run together without changing what a serial run reports."""
from __future__ import annotations

import contextlib
import importlib.util
import io
import re
import sys
import unittest
from pathlib import Path
from unittest.mock import patch

SCRIPT = Path(__file__).resolve().parents[2] / "build/scripts/docs/run-docs-automation.py"
SPEC = importlib.util.spec_from_file_location("run_docs_automation_groups_under_test", SCRIPT)
automation = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = automation
SPEC.loader.exec_module(automation)


class ReadOnlyGroupTests(unittest.TestCase):
    def run_profile(self, selected: list[str], failing: str | None = None, *extra: str) -> tuple[int, list[str], list[str]]:
        calls: list[str] = []

        def fake(name, root, extra_args=None):
            calls.append(name)
            code = int(name == failing)
            return automation.ScriptResult(name, [name], code, 0.0, "failed" if code else "success", None, "broken" if code else None)

        out = io.StringIO()
        with patch.object(automation, "run_script_with_args", side_effect=fake), \
                patch.object(sys, "argv", ["run", "--scripts", ",".join(selected), *extra]), \
                contextlib.redirect_stdout(out), contextlib.redirect_stderr(io.StringIO()):
            code = automation.main()
        return code, calls, re.findall(r"^Running ([\w-]+)\.\.\.$", out.getvalue(), re.M)

    def test_groups_keep_order_and_isolate_writers(self):
        self.assertEqual(automation.script_groups(["check-endpoint-reference", "check-cli-flag-docs", "scan-todos",
                                                   "check-doc-path-references", "generate-coverage"]),
                         [["check-endpoint-reference", "check-cli-flag-docs"], ["scan-todos"],
                          ["check-doc-path-references"], ["generate-coverage"]])

    def test_configured_read_only_scripts_have_no_output_argument(self):
        for name in automation.READ_ONLY_SCRIPTS:
            arguments = [str(argument) for argument in automation.SCRIPT_CONFIG[name].get("args", [])]
            self.assertLessEqual(set(arguments), {"--check", "--summary"}, name)
            self.assertNotIn("output", automation.SCRIPT_CONFIG[name])
            source = (SCRIPT.parent / str(automation.SCRIPT_CONFIG[name]["script"])).read_text(encoding="utf-8")
            if str(automation.SCRIPT_CONFIG[name]["script"]).startswith("render-") or "write_text" in source:
                self.assertTrue(arguments == ["--check"] or "--update-baseline" in source, name)

    def test_each_script_runs_once_and_is_reported_in_order(self):
        selected = ["check-endpoint-reference", "check-cli-flag-docs", "scan-todos", "check-doc-path-references"]
        code, calls, reported = self.run_profile(selected)
        self.assertEqual((code, sorted(calls), reported), (0, sorted(selected), selected))
        self.assertEqual(set(calls[:2]), set(selected[:2]), "a writer waits for the checks before it")

    def test_failure_stops_later_scripts_and_hides_later_results_as_in_a_serial_run(self):
        code, calls, reported = self.run_profile(
            ["check-endpoint-reference", "check-cli-flag-docs", "scan-todos"], "check-endpoint-reference")
        self.assertEqual((code, reported), (1, ["check-endpoint-reference"]))
        self.assertNotIn("scan-todos", calls)


if __name__ == "__main__":
    unittest.main()
