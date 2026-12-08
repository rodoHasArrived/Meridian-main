"""Tests for build/scripts/check-execution-log-sanitization.py.

The checker had no consumer, so five unsanitized log sites accumulated unnoticed. The
last test runs it over the real tree: the script-test lane now fails when a caller-supplied
value reaches an execution or risk logger without ``LogSanitizer.Sanitize``.
"""

from __future__ import annotations

import importlib.util
import sys
import tempfile
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
SCRIPT_PATH = REPO_ROOT / "build" / "scripts" / "check-execution-log-sanitization.py"
SPEC = importlib.util.spec_from_file_location("check_execution_log_sanitization", SCRIPT_PATH)
assert SPEC and SPEC.loader
checker = importlib.util.module_from_spec(SPEC)
sys.modules["check_execution_log_sanitization"] = checker
SPEC.loader.exec_module(checker)


def findings_for(source: str) -> list[tuple[str, int, str]]:
    """Run the checker over a throwaway tree holding one execution source file."""
    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temp_dir:
        root = Path(temp_dir)
        for module in checker.ROOTS:
            (root / module).mkdir(parents=True, exist_ok=True)
        (root / "src/Meridian.Execution/Sample.cs").write_text(source, encoding="utf-8")
        return checker.findings(root)


class CheckExecutionLogSanitizationTests(unittest.TestCase):
    def test_raw_caller_value_is_reported(self) -> None:
        found = findings_for(
            'class A { void M() { _logger.LogError(ex, "Order {OrderId} failed", orderId); } }'
        )

        self.assertEqual(found, [("src/Meridian.Execution/Sample.cs", 1, "orderId")])

    def test_sanitized_caller_value_passes(self) -> None:
        found = findings_for(
            'class A { void M() { _logger.LogError(ex, "Order {OrderId} failed", '
            "LogSanitizer.Sanitize(orderId)); } }"
        )

        self.assertEqual(found, [])

    def test_each_unsanitized_argument_is_reported_separately(self) -> None:
        found = findings_for(
            "class A { void M() {\n"
            '    _logger.LogWarning("{Symbol} {Reason}", LogSanitizer.Sanitize(symbol), reason);\n'
            "} }"
        )

        self.assertEqual(found, [("src/Meridian.Execution/Sample.cs", 2, "reason")])

    def test_repository_execution_and_risk_logs_are_sanitized(self) -> None:
        found = checker.findings(REPO_ROOT)

        self.assertEqual(
            found,
            [],
            "Wrap each value in LogSanitizer.Sanitize(...); see src/Meridian.Execution/README.md",
        )


if __name__ == "__main__":
    unittest.main()
