"""Protocol and validation tests for tools/interop/nautilus_worker.py that need no NautilusTrader.

The real-engine path is covered by NautilusWorkerIntegrationTests in Meridian.Backtesting.Tests.
"""

import importlib.util
import json
from pathlib import Path
import subprocess
import sys
import unittest

WORKER = Path(__file__).resolve().parents[2] / "tools/interop/nautilus_worker.py"
spec = importlib.util.spec_from_file_location("nautilus_worker", WORKER)
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


def request(**overrides):
    base = {
        "schema": worker.REQUEST_SCHEMA,
        "instrument": {"symbol": "SYNTH", "currency": "USD", "kind": "equity", "multiplier": "1"},
        "barSpec": "1-DAY",
        "startingCash": [{"currency": "USD", "amount": "100000"}],
        "orders": [{"barIndex": 0, "side": "buy", "quantity": "100", "type": "market"}],
        "fees": {"kind": "per_unit", "perUnit": "0.005"},
        "fill": {"slippageProbability": "0", "seed": 0},
    }
    base.update(overrides)
    return base


class ValidateTests(unittest.TestCase):
    def test_supported_request_has_no_unsupported_features(self):
        self.assertEqual(worker._validate(request()), [])

    def test_unsupported_features_are_listed_not_substituted(self):
        unsupported = worker._validate(request(
            instrument={"symbol": "ESZ6", "currency": "USD", "kind": "future", "multiplier": "50"},
            barSpec="1-HOUR",
            startingCash=[{"currency": "EUR", "amount": "1"}],
            orders=[{"barIndex": 0, "side": "buy", "quantity": "1.5", "type": "stop"}],
            fees={"kind": "maker_taker"},
            fill={"slippageProbability": "0.5"},
        ))
        joined = " | ".join(unsupported)
        for fragment in ("kind 'future'", "multiplier", "bar spec", "currency differs", "type 'stop'",
                         "positive whole number", "fee model", "slippage"):
            self.assertIn(fragment, joined)

    def test_gtc_limit_on_the_price_grid_is_supported(self):
        orders = [{"barIndex": 0, "side": "buy", "quantity": "100", "type": "limit", "limitPrice": "100.60",
                   "timeInForce": "gtc"}]
        self.assertEqual(worker._validate(request(orders=orders)), [])

    def test_limit_orders_the_worker_cannot_honour_are_listed(self):
        orders = [
            {"barIndex": 0, "side": "buy", "quantity": "100", "type": "limit", "limitPrice": "100.605"},
            {"barIndex": 0, "side": "buy", "quantity": "100", "type": "limit", "limitPrice": "100", "timeInForce": "day"},
            {"barIndex": 0, "side": "buy", "quantity": "100", "type": "limit", "limitPrice": "0"},
            {"barIndex": 0, "side": "buy", "quantity": "100", "type": "market", "limitPrice": "100"},
        ]
        joined = " | ".join(worker._validate(request(orders=orders)))
        for fragment in ("price grid", "time in force 'day'", "not positive", "market order cannot carry a limit price"):
            self.assertIn(fragment, joined)

    def test_limit_without_a_price_raises(self):
        with self.assertRaises(ValueError):
            worker._validate(request(orders=[{"barIndex": 0, "side": "buy", "quantity": "1", "type": "limit"}]))

    def test_non_decimal_values_raise(self):
        with self.assertRaises(ValueError):
            worker._validate(request(orders=[{"barIndex": 0, "side": "buy", "quantity": "lots"}]))
        with self.assertRaises(ValueError):
            worker._decimal("NaN", "x")


class ProtocolTests(unittest.TestCase):
    def run_worker(self, stdin, *args):
        completed = subprocess.run([sys.executable, "-I", str(WORKER), *args], input=stdin,
                                   capture_output=True, text=True, timeout=120, check=False)
        return completed.returncode, json.loads(completed.stdout.strip().splitlines()[-1])

    def test_every_outcome_is_one_result_document(self):
        code, document = self.run_worker("not json")
        self.assertEqual(document["schema"], worker.RESULT_SCHEMA)
        # Without nautilus_trader the worker says so; with it, the bad request is rejected.
        self.assertIn(document["status"], ("unavailable", "rejected"))
        self.assertIn(code, (2, 3))

    def test_wrong_schema_is_rejected_when_engine_present(self):
        code, document = self.run_worker(json.dumps(request(schema="other/v9")))
        if document["status"] == "unavailable":
            self.assertEqual(code, 3)
            self.assertIn("not installed", document["errors"][0])
        else:
            self.assertEqual((code, document["status"]), (2, "rejected"))


if __name__ == "__main__":
    unittest.main()
