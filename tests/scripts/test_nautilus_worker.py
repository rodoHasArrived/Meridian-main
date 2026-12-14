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
            {"barIndex": 0, "side": "buy", "quantity": "100", "type": "limit", "limitPrice": "100", "timeInForce": "fok"},
            {"barIndex": 0, "side": "buy", "quantity": "100", "type": "limit", "limitPrice": "0"},
            {"barIndex": 0, "side": "buy", "quantity": "100", "type": "market", "limitPrice": "100"},
        ]
        joined = " | ".join(worker._validate(request(orders=orders)))
        for fragment in ("price grid", "time in force 'fok'", "not positive", "market order cannot carry a limit price"):
            self.assertIn(fragment, joined)

    def test_day_and_ioc_limits_and_day_stops_are_supported_on_daily_bars(self):
        orders = [
            {"barIndex": 0, "side": "buy", "quantity": "100", "type": "market"},
            {"barIndex": 0, "side": "buy", "quantity": "100", "type": "limit", "limitPrice": "99.80", "timeInForce": "day"},
            {"barIndex": 0, "side": "buy", "quantity": "100", "type": "limit", "limitPrice": "100.60", "timeInForce": "ioc"},
            {"barIndex": 0, "side": "buy", "quantity": "100", "type": "stop_market", "stopPrice": "101.20", "timeInForce": "day"},
        ]
        self.assertEqual(worker._validate(request(orders=orders)), [])

    def test_time_in_force_the_worker_cannot_honour_is_listed(self):
        orders = [
            {"barIndex": 0, "side": "buy", "quantity": "100", "type": "stop_market", "stopPrice": "101.20", "timeInForce": "ioc"},
            {"barIndex": 0, "side": "buy", "quantity": "100", "type": "market", "timeInForce": "day"},
            {"barIndex": 0, "side": "buy", "quantity": "100", "type": "limit", "limitPrice": "99.80", "timeInForce": "day"},
        ]
        joined = " | ".join(worker._validate(request(orders=orders, barSpec="1-MINUTE")))
        for fragment in ("only 'gtc' or 'day' for stop-market", "market order cannot carry time in force 'day'",
                         "day orders need one bar per session"):
            self.assertIn(fragment, joined)

    def test_limit_without_a_price_raises(self):
        with self.assertRaises(ValueError):
            worker._validate(request(orders=[{"barIndex": 0, "side": "buy", "quantity": "1", "type": "limit"}]))

    def test_gtc_stop_market_on_the_price_grid_is_supported(self):
        orders = [{"barIndex": 0, "side": "buy", "quantity": "100", "type": "stop_market", "stopPrice": "101.20",
                   "timeInForce": "gtc"}]
        self.assertEqual(worker._validate(request(orders=orders)), [])

    def test_stop_orders_the_worker_cannot_honour_are_listed(self):
        orders = [
            {"barIndex": 0, "side": "buy", "quantity": "100", "type": "stop_limit", "stopPrice": "101", "limitPrice": "101.5"},
            {"barIndex": 0, "side": "buy", "quantity": "100", "type": "stop_market", "stopPrice": "101.205"},
            {"barIndex": 0, "side": "buy", "quantity": "100", "type": "stop_market", "stopPrice": "101", "limitPrice": "102"},
            {"barIndex": 0, "side": "buy", "quantity": "100", "type": "market", "stopPrice": "101"},
        ]
        joined = " | ".join(worker._validate(request(orders=orders)))
        for fragment in ("outside the bar's traded range", "price grid", "stop-market order cannot carry a limit price",
                         "market order cannot carry a stop price"):
            self.assertIn(fragment, joined)
        self.assertNotIn("a market order cannot carry a limit price", joined)

    def test_quarter_print_size_matches_nautilus_bar_decomposition(self):
        for volume, quarter in (("1000", "250"), ("1003", "250"), ("7", "1"), ("3", "1"), ("0", "1")):
            self.assertEqual(worker._quarter_print_size(worker.Decimal(volume)), worker.Decimal(quarter))

    def test_oversized_market_orders_are_supported_but_oversized_limit_and_stop_orders_are_refused(self):
        bars = [{"closeTimeUtc": "2026-03-02T21:00:00Z", "open": "100", "high": "101", "low": "99", "close": "100",
                 "volume": "2003"},
                {"closeTimeUtc": "2026-03-03T21:00:00Z", "open": "100", "high": "101", "low": "99", "close": "100",
                 "volume": "900"}]
        market = [{"barIndex": 0, "side": "buy", "quantity": "800", "type": "market"}]
        self.assertEqual(worker._validate(request(bars=bars, orders=market)), [])

        oversized = [
            {"barIndex": 0, "side": "buy", "quantity": "300", "type": "limit", "limitPrice": "99.50", "timeInForce": "gtc"},
            {"barIndex": 0, "side": "buy", "quantity": "300", "type": "stop_market", "stopPrice": "101.50",
             "timeInForce": "gtc"},
        ]
        unsupported = worker._validate(request(bars=bars, orders=oversized))
        # 300 is below a quarter of bar 0 (500) but above a quarter of bar 1 (225), where either could fill.
        self.assertEqual(len([u for u in unsupported if "larger than a quarter" in u]), 2)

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


try:
    import nautilus_trader  # noqa: F401

    HAVE_NAUTILUS = True
except ImportError:
    HAVE_NAUTILUS = False


@unittest.skipUnless(HAVE_NAUTILUS, "nautilus_trader is not installed; stop-limit observation not re-checked")
class StopLimitObservationTests(unittest.TestCase):
    """Pins the observation behind the worker's stop-limit refusal, so an upgrade re-checks it.

    A buy stop-limit (stop 101.00, limit 101.50) submitted at a 100.00 close, then a bar that opens at
    101.20 and trades only between 101.10 and 101.40. NautilusTrader 1.231.0 fills it at 101.00, a
    price the bar never traded. If this starts failing, the behaviour changed: characterise it before
    lifting the refusal.
    """

    def test_stop_limit_gap_fill_is_outside_the_bar_range(self):
        import warnings
        from decimal import Decimal

        from nautilus_trader.backtest.config import BacktestEngineConfig
        from nautilus_trader.backtest.engine import BacktestEngine
        from nautilus_trader.backtest.models import FillModel
        from nautilus_trader.config import LoggingConfig, StrategyConfig
        from nautilus_trader.model.currencies import USD
        from nautilus_trader.model.data import Bar, BarType
        from nautilus_trader.model.enums import AccountType, OmsType, OrderSide, TimeInForce, TriggerType
        from nautilus_trader.model.identifiers import InstrumentId, Symbol, TraderId, Venue
        from nautilus_trader.model.instruments import Equity
        from nautilus_trader.model.objects import Money, Price, Quantity
        from nautilus_trader.trading.strategy import Strategy

        warnings.simplefilter("ignore")
        price = lambda value: Price(Decimal(value), 2)  # noqa: E731
        venue = Venue("SIM")
        instrument_id = InstrumentId(Symbol("SYNTH"), venue)
        bar_type = BarType.from_str(f"{instrument_id}-1-DAY-LAST-EXTERNAL")
        day = 86_400_000_000_000
        bars = [
            Bar(bar_type, price("100"), price("100"), price("100"), price("100"), Quantity.from_int(1000), day, day),
            Bar(bar_type, price("101.20"), price("101.40"), price("101.10"), price("101.30"), Quantity.from_int(1000), 2 * day, 2 * day),
        ]

        class Config(StrategyConfig, frozen=True):
            pass

        class SubmitOnFirstBar(Strategy):
            def __init__(self):
                super().__init__(Config())
                self.submitted = False

            def on_start(self):
                self.subscribe_bars(bar_type)

            def on_bar(self, bar):
                if not self.submitted:
                    self.submitted = True
                    self.submit_order(self.order_factory.stop_limit(
                        instrument_id=instrument_id, order_side=OrderSide.BUY, quantity=Quantity.from_int(100),
                        price=price("101.50"), trigger_price=price("101.00"), trigger_type=TriggerType.LAST_PRICE,
                        time_in_force=TimeInForce.GTC))

        engine = BacktestEngine(BacktestEngineConfig(trader_id=TraderId("MERIDIAN-001"),
                                                     logging=LoggingConfig(log_level="ERROR", bypass_logging=True)))
        try:
            engine.add_venue(venue=venue, oms_type=OmsType.NETTING, account_type=AccountType.CASH, base_currency=USD,
                             starting_balances=[Money(1_000_000, USD)],
                             fill_model=FillModel(prob_fill_on_limit=1.0, prob_slippage=0.0, random_seed=0),
                             bar_execution=True, bar_adaptive_high_low_ordering=False, liquidity_consumption=False)
            engine.add_instrument(Equity(instrument_id=instrument_id, raw_symbol=Symbol("SYNTH"), currency=USD,
                                         price_precision=2, price_increment=price("0.01"), lot_size=Quantity.from_int(1),
                                         ts_event=0, ts_init=0))
            engine.add_data(bars)
            engine.add_strategy(SubmitOnFirstBar())
            engine.run()
            fills = [event.last_px.as_decimal() for order in engine.cache.orders() for event in order.events
                     if type(event).__name__ == "OrderFilled"]
        finally:
            engine.dispose()

        self.assertEqual(nautilus_trader.__version__, "1.231.0", "re-characterise stop-limit fills for this version")
        self.assertEqual(fills, [Decimal("101.00")])
        self.assertLess(fills[0], Decimal("101.10"), "fill is below the bar's low")


@unittest.skipUnless(HAVE_NAUTILUS, "nautilus_trader is not installed; time-in-force observations not re-checked")
class TimeInForceObservationTests(unittest.TestCase):
    """Pins the venue behaviour behind the worker's time-in-force handling, so an upgrade re-checks it.

    A DAY limit buy at 99.00 and an IOC limit buy at 99.95 are submitted at a 100.00 close; the next bar
    trades 99.90-100.60 and the one after reaches 98.80. NautilusTrader 1.231.0 never expires the DAY
    order (it fills two sessions later, at 99.00), which is why the worker cancels day orders itself;
    the IOC order is cancelled at submission, without seeing the next bar that would have filled it.
    """

    def test_venue_leaves_day_orders_working_and_cancels_ioc_at_submission(self):
        import warnings
        from decimal import Decimal

        from nautilus_trader.backtest.config import BacktestEngineConfig
        from nautilus_trader.backtest.engine import BacktestEngine
        from nautilus_trader.backtest.models import FillModel
        from nautilus_trader.config import LoggingConfig, StrategyConfig
        from nautilus_trader.model.currencies import USD
        from nautilus_trader.model.data import Bar, BarType
        from nautilus_trader.model.enums import AccountType, BookType, OmsType, OrderSide, TimeInForce
        from nautilus_trader.model.identifiers import InstrumentId, Symbol, TraderId, Venue
        from nautilus_trader.model.instruments import Equity
        from nautilus_trader.model.objects import Money, Price, Quantity
        from nautilus_trader.trading.strategy import Strategy

        warnings.simplefilter("ignore")
        price = lambda value: Price(Decimal(value), 2)  # noqa: E731
        venue = Venue("SIM")
        instrument_id = InstrumentId(Symbol("SYNTH"), venue)
        bar_type = BarType.from_str(f"{instrument_id}-1-DAY-LAST-EXTERNAL")
        day = 86_400_000_000_000
        bars = [
            Bar(bar_type, price("100"), price("100.50"), price("99.50"), price("100"), Quantity.from_int(100000), day, day),
            Bar(bar_type, price("100.20"), price("100.60"), price("99.90"), price("100.40"), Quantity.from_int(100000), 2 * day, 2 * day),
            Bar(bar_type, price("100.40"), price("100.50"), price("98.80"), price("99.00"), Quantity.from_int(100000), 3 * day, 3 * day),
        ]

        class Config(StrategyConfig, frozen=True):
            pass

        class SubmitOnFirstBar(Strategy):
            def __init__(self):
                super().__init__(Config())
                self.submitted = False

            def on_start(self):
                self.subscribe_bars(bar_type)

            def on_bar(self, bar):
                if not self.submitted:
                    self.submitted = True
                    for limit, tif in (("99.00", TimeInForce.DAY), ("99.95", TimeInForce.IOC)):
                        self.submit_order(self.order_factory.limit(
                            instrument_id=instrument_id, order_side=OrderSide.BUY, quantity=Quantity.from_int(10),
                            price=price(limit), time_in_force=tif))

        engine = BacktestEngine(BacktestEngineConfig(trader_id=TraderId("MERIDIAN-001"),
                                                     logging=LoggingConfig(log_level="ERROR", bypass_logging=True)))
        try:
            engine.add_venue(venue=venue, oms_type=OmsType.NETTING, account_type=AccountType.CASH, base_currency=USD,
                             starting_balances=[Money(1_000_000, USD)],
                             fill_model=FillModel(prob_fill_on_limit=1.0, prob_slippage=0.0, random_seed=0),
                             bar_execution=True, bar_adaptive_high_low_ordering=False, liquidity_consumption=False,
                             book_type=BookType.L1_MBP)
            engine.add_instrument(Equity(instrument_id=instrument_id, raw_symbol=Symbol("SYNTH"), currency=USD,
                                         price_precision=2, price_increment=price("0.01"), lot_size=Quantity.from_int(1),
                                         ts_event=0, ts_init=0))
            engine.add_data(bars)
            engine.add_strategy(SubmitOnFirstBar())
            engine.run()
            outcomes = {}
            for order in engine.cache.orders():
                fills = [(event.last_px.as_decimal(), event.ts_event) for event in order.events
                         if type(event).__name__ == "OrderFilled"]
                outcomes[str(order.price)] = (order.status_string(), fills,
                                              [event.ts_event for event in order.events if type(event).__name__ == "OrderCanceled"])
        finally:
            engine.dispose()

        self.assertEqual(nautilus_trader.__version__, "1.231.0", "re-characterise time-in-force handling for this version")
        # DAY: still working after its session ended, filled on the third bar.
        self.assertEqual(outcomes["99.00"][0], "FILLED")
        self.assertEqual(outcomes["99.00"][1], [(Decimal("99.00"), 3 * day)])
        # IOC: cancelled at the submission bar's timestamp; bar 2's 99.90 low never reached it.
        self.assertEqual(outcomes["99.95"][0], "CANCELED")
        self.assertEqual(outcomes["99.95"][2], [day])


if __name__ == "__main__":
    unittest.main()
