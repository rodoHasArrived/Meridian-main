import importlib.util
import subprocess
import unittest
from decimal import Decimal
from pathlib import Path
from unittest.mock import patch


SCRIPT = Path(__file__).resolve().parents[2] / "build/scripts/verification/ledger-differential.py"
SPEC = importlib.util.spec_from_file_location("ledger_differential", SCRIPT)
ledger = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(ledger)


class LedgerDifferentialTests(unittest.TestCase):
    def test_meridian_report_preserves_signed_decimal_balances(self):
        text = """[info] startup
         $107.00  Assets:Cash
        $-100.00  Equity:Capital
          $-7.00  Income:Interest
--------------------
               0
[info] stopped
"""
        self.assertEqual(ledger.parse_meridian(text), ledger.EXPECTED)

    def test_meridian_report_refuses_missing_or_nonzero_total(self):
        incomplete = "         $107.00  Assets:Cash\n--------------------\n               0\n"
        with self.assertRaisesRegex(ValueError, "account set"):
            ledger.parse_meridian(incomplete)
        nonzero = """\
         $107.00  Assets:Cash
        $-100.00  Equity:Capital
          $-7.00  Income:Interest
--------------------
            $1.00
"""
        with self.assertRaisesRegex(ValueError, "total"):
            ledger.parse_meridian(nonzero)

    def test_reference_refuses_missing_duplicate_or_malformed_rows(self):
        valid = "Assets:Cash\t107\nEquity:Capital\t-100\nIncome:Interest\t-7\n"
        self.assertEqual(ledger.parse_reference(valid), ledger.EXPECTED)
        for invalid in (valid.replace("Income:Interest\t-7\n", ""), valid + "Assets:Cash\t0\n", valid.replace("-7\n", "-7.001\n")):
            with self.subTest(invalid=invalid), self.assertRaises(ValueError):
                ledger.parse_reference(invalid)

    def test_balanced_changed_correction_is_detectable(self):
        correct = ledger.parse_reference("Assets:Cash\t107\nEquity:Capital\t-100\nIncome:Interest\t-7\n")
        altered = ledger.parse_reference("Assets:Cash\t106.99\nEquity:Capital\t-100\nIncome:Interest\t-6.99\n")
        self.assertEqual(sum(altered.values()), Decimal("0"))
        self.assertNotEqual(altered, correct)

    def test_external_process_failures_are_not_success(self):
        failure = subprocess.CompletedProcess(["ledger"], 1, "", "invalid journal")
        with patch.object(ledger.subprocess, "run", return_value=failure), self.assertRaisesRegex(RuntimeError, "invalid journal"):
            ledger.run(["ledger"], ".", {})
        with patch.object(ledger.subprocess, "run", side_effect=subprocess.TimeoutExpired("ledger", 30)), self.assertRaises(subprocess.TimeoutExpired):
            ledger.run(["ledger"], ".", {})

    def test_verifier_rejects_an_undetected_correction(self):
        reference = "Assets:Cash\t107\nEquity:Capital\t-100\nIncome:Interest\t-7\n"
        meridian = """\
         $107.00  Assets:Cash
        $-100.00  Equity:Capital
          $-7.00  Income:Interest
--------------------
               0
"""
        with patch.object(ledger, "run", side_effect=["Ledger test", reference, reference, meridian, meridian]):
            with self.assertRaisesRegex(ValueError, "not detected"):
                ledger.verify("/dotnet", "/meridian.dll", "/ledger")

    def test_verifier_accepts_correct_reference_and_detects_one_cent_drift(self):
        reference = "Assets:Cash\t107\nEquity:Capital\t-100\nIncome:Interest\t-7\n"
        meridian = """\
         $107.00  Assets:Cash
        $-100.00  Equity:Capital
          $-7.00  Income:Interest
--------------------
               0
"""
        changed = meridian.replace("$107.00", "$106.99").replace("$-7.00", "$-6.99")
        changed_reference = "Assets:Cash\t106.99\nEquity:Capital\t-100\nIncome:Interest\t-6.99\n"
        with patch.object(ledger, "run", side_effect=["Ledger test", reference, changed_reference, meridian, changed]) as run:
            self.assertEqual(ledger.verify("/dotnet", "/meridian.dll", "/ledger"), "Ledger test")
            for call in run.call_args_list:
                environment = call.args[2]
                self.assertNotIn("LD_LIBRARY_PATH", environment)
                self.assertNotIn("DYLD_LIBRARY_PATH", environment)
                self.assertNotIn("DOTNET_ROOT", environment)

    def test_verifier_rejects_reference_mismatch(self):
        reference = "Assets:Cash\t106.99\nEquity:Capital\t-100\nIncome:Interest\t-6.99\n"
        meridian = """\
         $107.00  Assets:Cash
        $-100.00  Equity:Capital
          $-7.00  Income:Interest
--------------------
               0
"""
        changed = meridian.replace("$107.00", "$106.99").replace("$-7.00", "$-6.99")
        with patch.object(ledger, "run", side_effect=["Ledger test", reference, reference, meridian, changed]):
            with self.assertRaisesRegex(ValueError, "synthetic balance mismatch"):
                ledger.verify("/dotnet", "/meridian.dll", "/ledger")

    def test_verifier_rejects_reference_missing_the_changed_correction(self):
        reference = "Assets:Cash\t107\nEquity:Capital\t-100\nIncome:Interest\t-7\n"
        meridian = """\
         $107.00  Assets:Cash
        $-100.00  Equity:Capital
          $-7.00  Income:Interest
--------------------
               0
"""
        changed = meridian.replace("$107.00", "$106.99").replace("$-7.00", "$-6.99")
        with patch.object(ledger, "run", side_effect=["Ledger test", reference, reference, meridian, changed]):
            with self.assertRaisesRegex(ValueError, "not detected"):
                ledger.verify("/dotnet", "/meridian.dll", "/ledger")


if __name__ == "__main__":
    unittest.main()
