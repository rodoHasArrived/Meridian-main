"""Meridian NautilusTrader worker: run one deterministic bar backtest in an isolated process.

Protocol: read one ``meridian.engine-run-request/v1`` JSON document from stdin and write one
``meridian.engine-run-result/v1`` JSON document to stdout. Nothing else is written to stdout.

This worker imports the *unmodified*, separately installed ``nautilus_trader`` package
(LGPL-3.0-or-later, https://github.com/nautechsystems/nautilus_trader). Meridian does not vendor,
modify, or redistribute NautilusTrader; the operator installs it into their own Python
environment (``pip install nautilus_trader``). See docs/integrations/external-engine-interop.md.

The worker is deliberately narrow. It supports:
- one cash-account equity instrument in one currency, whole-share quantities,
- daily or minute LAST bars that Meridian supplies (synthetic or reconciled),
- market orders, and limit and stop-market orders, scheduled by bar index (submitted when that bar
  closes), with limit and stop prices on the instrument's price grid. Limit and stop-market orders are
  good-til-cancelled or, on daily bars, day orders; limit orders may also be immediate-or-cancel.
  NautilusTrader 1.231.0's simulated venue never expires a DAY order (only orders with an expire
  time), so the worker cancels a day order itself once the first session after its submission has
  traded (declared as ``dayExpiryModel``). Immediate-or-cancel orders are left to the venue, which
  judges them once at submission against the last close (declared as ``iocModel``),
- a per-unit commission or no commission, and zero-slippage fills,
- market orders of any size: a market order larger than the bar's last trade print fills that
  print's size at the close and the remainder one price increment through it (NautilusTrader's L1
  "exhausted book" behaviour, declared as ``barLiquidityModel``). Limit and stop orders larger than
  a quarter of a bar's volume are refused, because their split fills are not characterised.

Everything else is rejected with an explicit ``unsupported`` entry; nothing is substituted.
Monetary amounts and prices cross the boundary as decimal strings.
"""

from __future__ import annotations

import json
import sys
import warnings
from datetime import datetime
from decimal import Decimal, InvalidOperation

REQUEST_SCHEMA = "meridian.engine-run-request/v1"
RESULT_SCHEMA = "meridian.engine-run-result/v1"
ADAPTER_VERSION = "1.4.0"
SUPPORTED_BAR_SPECS = {"1-DAY": "1-DAY", "1-MINUTE": "1-MINUTE"}
# The limit execution the adapter configures and reports. Meridian maps it to a named convention
# only when every one of these settings is exactly as declared here.
LIMIT_FILL_MODEL = "l1-bar-marketable-at-submission-close-else-touch-at-limit"
PROB_FILL_ON_LIMIT = "1"
STOP_MARKET_FILL_MODEL = "l1-bar-touch-at-stop-gap-at-open"
# How much of a market order a bar absorbs: the last trade print's size at the close, the remainder
# one increment through it. Meridian maps it to a named convention only together with L1_MBP,
# liquidity_consumption=False and bar_adaptive_high_low_ordering=False.
BAR_LIQUIDITY_MODEL = "l1-bar-last-print-size-then-one-tick-through"
# How day and immediate-or-cancel orders end. Meridian maps them to named conventions only when they
# are exactly these.
DAY_EXPIRY_MODEL = "adapter-cancels-after-first-session-bar-after-submission"
VENUE_DAY_EXPIRY = "none-observed-1.231.0"
IOC_MODEL = "venue-at-submission-against-last-close-then-cancel"
TIME_IN_FORCE = {"gtc": "GTC", "day": "DAY", "ioc": "IOC"}
STOP_LIMIT_REFUSAL = (
    "NautilusTrader 1.231.0 bar fills for stop-limit orders were observed at prices outside the bar's traded range "
    "and are not characterised; stop-limit is not run by this adapter"
)


def _emit(document: dict) -> None:
    sys.stdout.write(json.dumps(document, sort_keys=True))
    sys.stdout.write("\n")
    sys.stdout.flush()


def _result(status: str, engine_version: str | None, **extra) -> dict:
    document = {
        "schema": RESULT_SCHEMA,
        "status": status,
        "engine": {"name": "nautilus_trader", "version": engine_version, "adapterVersion": ADAPTER_VERSION},
        "errors": [],
        "warnings": [],
        "unsupported": [],
        "fills": [],
        "endingCash": {},
        "positions": [],
    }
    document.update(extra)
    return document


def _decimal(value, field: str) -> Decimal:
    try:
        parsed = Decimal(str(value))
    except (InvalidOperation, TypeError) as error:
        raise ValueError(f"{field} is not a decimal: {value!r}") from error
    if not parsed.is_finite():
        raise ValueError(f"{field} is not finite: {value!r}")
    return parsed


def _quarter_print_size(volume: Decimal) -> Decimal:
    """NautilusTrader's open/high/low print size for a bar: floor(volume / 4), at least one unit."""
    return max(volume // 4, Decimal(1))


def _validate(request: dict) -> list[str]:
    """Return the request features this worker cannot honor faithfully."""
    unsupported: list[str] = []
    volumes = [
        _decimal(bar.get("volume", "0"), f"bars[{index}].volume") for index, bar in enumerate(request.get("bars") or [])
    ]
    instrument = request.get("instrument") or {}
    if instrument.get("kind", "equity") != "equity":
        unsupported.append(f"instrument kind '{instrument.get('kind')}' (only 'equity')")
    if _decimal(instrument.get("multiplier", "1"), "instrument.multiplier") != 1:
        unsupported.append("contract multiplier other than 1")
    if request.get("barSpec") not in SUPPORTED_BAR_SPECS:
        unsupported.append(f"bar spec '{request.get('barSpec')}' (only 1-DAY or 1-MINUTE)")
    cash = request.get("startingCash") or []
    if len(cash) != 1:
        unsupported.append("starting cash in more than one currency")
    elif cash[0].get("currency") != instrument.get("currency"):
        unsupported.append("starting cash currency differs from the instrument quote currency")
    price_precision = int(instrument.get("pricePrecision", 2))
    for index, order in enumerate(request.get("orders") or []):
        order_type = order.get("type", "market")
        if order_type == "stop_limit":
            unsupported.append(f"order {index}: {STOP_LIMIT_REFUSAL}")
        elif order_type not in ("market", "limit", "stop_market"):
            unsupported.append(f"order {index}: type '{order_type}' (only 'market', 'limit' or 'stop_market')")
        if order_type == "stop_market":
            stop = _decimal(order.get("stopPrice"), f"orders[{index}].stopPrice")
            if stop <= 0:
                unsupported.append(f"order {index}: stop price {stop} is not positive")
            elif stop.normalize().as_tuple().exponent < -price_precision:
                unsupported.append(f"order {index}: stop price {stop} is not on the {price_precision}-decimal price grid")
            if order.get("timeInForce", "gtc") not in ("gtc", "day"):
                unsupported.append(f"order {index}: time in force '{order.get('timeInForce')}' (only 'gtc' or 'day' for stop-market)")
            if "limitPrice" in order:
                unsupported.append(f"order {index}: a stop-market order cannot carry a limit price")
        elif "stopPrice" in order and order_type in ("market", "limit"):
            unsupported.append(f"order {index}: a {order_type} order cannot carry a stop price")
        elif order_type == "limit":
            limit = _decimal(order.get("limitPrice"), f"orders[{index}].limitPrice")
            if limit <= 0:
                unsupported.append(f"order {index}: limit price {limit} is not positive")
            elif limit.normalize().as_tuple().exponent < -price_precision:
                unsupported.append(f"order {index}: limit price {limit} is not on the {price_precision}-decimal price grid")
            if order.get("timeInForce", "gtc") not in TIME_IN_FORCE:
                unsupported.append(f"order {index}: time in force '{order.get('timeInForce')}' (only 'gtc', 'day' or 'ioc')")
        elif order_type == "market" and "limitPrice" in order:
            unsupported.append(f"order {index}: a market order cannot carry a limit price")
        quantity = _decimal(order.get("quantity"), f"orders[{index}].quantity")
        if quantity <= 0 or quantity != quantity.to_integral_value():
            unsupported.append(f"order {index}: quantity {quantity} is not a positive whole number")
        elif order_type in ("limit", "stop_market"):
            bar_index = int(order.get("barIndex", 0))
            if any(quantity > _quarter_print_size(volume) for volume in volumes[max(bar_index, 0):]):
                unsupported.append(
                    f"order {index}: a {order_type} order of {quantity} is larger than a quarter of a bar's volume; "
                    "NautilusTrader's split fills for such orders are not characterised"
                )
        if order_type == "market" and order.get("timeInForce", "gtc") != "gtc":
            unsupported.append(f"order {index}: a market order cannot carry time in force '{order.get('timeInForce')}'")
        if order.get("timeInForce") == "day" and request.get("barSpec") != "1-DAY":
            unsupported.append(f"order {index}: day orders need one bar per session (1-DAY); the venue does not expire them itself")
        if order.get("side") not in ("buy", "sell"):
            unsupported.append(f"order {index}: side '{order.get('side')}'")
    fees = request.get("fees") or {"kind": "none"}
    if fees.get("kind") not in ("none", "per_unit"):
        unsupported.append(f"fee model '{fees.get('kind')}' (only 'none' or 'per_unit')")
    fill = request.get("fill") or {}
    if _decimal(fill.get("slippageProbability", "0"), "fill.slippageProbability") != 0:
        unsupported.append("probabilistic slippage (only zero-slippage fills)")
    return unsupported


def _run(request: dict, engine_version: str) -> dict:
    from nautilus_trader.backtest.config import BacktestEngineConfig
    from nautilus_trader.backtest.engine import BacktestEngine
    from nautilus_trader.backtest.models import FillModel, PerContractFeeModel
    from nautilus_trader.config import LoggingConfig, StrategyConfig
    from nautilus_trader.model.currencies import Currency
    from nautilus_trader.model.data import Bar, BarType
    from nautilus_trader.model.enums import AccountType, BookType, LiquiditySide, OmsType, OrderSide, TimeInForce, TriggerType
    from nautilus_trader.model.identifiers import InstrumentId, Symbol, TraderId, Venue
    from nautilus_trader.model.instruments import Equity
    from nautilus_trader.model.objects import Money, Price, Quantity
    from nautilus_trader.trading.strategy import Strategy

    instrument_request = request["instrument"]
    currency = Currency.from_str(instrument_request["currency"])
    venue = Venue(instrument_request.get("venue", "SIM"))
    price_precision = int(instrument_request.get("pricePrecision", 2))
    instrument_id = InstrumentId(Symbol(instrument_request["symbol"]), venue)
    instrument = Equity(
        instrument_id=instrument_id,
        raw_symbol=Symbol(instrument_request["symbol"]),
        currency=currency,
        price_precision=price_precision,
        price_increment=Price(Decimal(1).scaleb(-price_precision), price_precision),
        lot_size=Quantity.from_int(1),
        ts_event=0,
        ts_init=0,
    )

    bar_type = BarType.from_str(f"{instrument_id}-{SUPPORTED_BAR_SPECS[request['barSpec']]}-LAST-EXTERNAL")
    bars = []
    for index, raw in enumerate(request["bars"]):
        ts = int(datetime.fromisoformat(raw["closeTimeUtc"].replace("Z", "+00:00")).timestamp() * 1_000_000_000)
        bars.append(
            Bar(
                bar_type=bar_type,
                open=Price(_decimal(raw["open"], f"bars[{index}].open"), price_precision),
                high=Price(_decimal(raw["high"], f"bars[{index}].high"), price_precision),
                low=Price(_decimal(raw["low"], f"bars[{index}].low"), price_precision),
                close=Price(_decimal(raw["close"], f"bars[{index}].close"), price_precision),
                volume=Quantity(_decimal(raw.get("volume", "0"), f"bars[{index}].volume"), 0),
                ts_event=ts,
                ts_init=ts,
            )
        )

    schedule: dict[int, list[dict]] = {}
    for order in request.get("orders") or []:
        schedule.setdefault(int(order["barIndex"]), []).append(order)

    class ScheduledOrdersConfig(StrategyConfig, frozen=True):
        instrument_id: InstrumentId
        bar_type: BarType

    submitted: dict[str, tuple[int, str, str | None, str | None, str]] = {}
    day_orders: list = []
    day_cancellations: list[dict] = []

    class ScheduledOrders(Strategy):
        def __init__(self, config: ScheduledOrdersConfig) -> None:
            super().__init__(config)
            self._bar_index = -1

        def on_start(self) -> None:
            self.subscribe_bars(self.config.bar_type)

        def on_bar(self, bar: Bar) -> None:
            self._bar_index += 1
            # The venue has already matched this bar. A day order submitted at an earlier close has
            # now had its whole session, so cancel whatever is left before the next bar can fill it.
            for order, bar_index in list(day_orders):
                if bar_index < self._bar_index:
                    day_orders.remove((order, bar_index))
                    current = self.cache.order(order.client_order_id)
                    if current is not None and current.is_open:
                        self.cancel_order(current)
                        day_cancellations.append(
                            {"clientOrderId": order.client_order_id.value, "barIndex": bar_index,
                             "expiredAfterBar": self._bar_index})
            for planned in schedule.get(self._bar_index, []):
                side = OrderSide.BUY if planned["side"] == "buy" else OrderSide.SELL
                quantity = Quantity.from_str(str(planned["quantity"]))
                order_type = planned.get("type", "market")
                tif = planned.get("timeInForce", "gtc")
                time_in_force = getattr(TimeInForce, TIME_IN_FORCE[tif])
                if order_type == "stop_market":
                    order = self.order_factory.stop_market(
                        instrument_id=self.config.instrument_id,
                        order_side=side,
                        quantity=quantity,
                        trigger_price=Price(_decimal(planned["stopPrice"], "stopPrice"), price_precision),
                        trigger_type=TriggerType.LAST_PRICE,
                        time_in_force=time_in_force,
                    )
                elif order_type == "limit":
                    order = self.order_factory.limit(
                        instrument_id=self.config.instrument_id,
                        order_side=side,
                        quantity=quantity,
                        price=Price(_decimal(planned["limitPrice"], "limitPrice"), price_precision),
                        time_in_force=time_in_force,
                    )
                else:
                    order = self.order_factory.market(
                        instrument_id=self.config.instrument_id,
                        order_side=side,
                        quantity=quantity,
                    )
                submitted[order.client_order_id.value] = (
                    self._bar_index, order_type, planned.get("limitPrice"), planned.get("stopPrice"),
                    tif if order_type != "market" else "gtc")
                if order_type != "market" and tif == "day":
                    day_orders.append((order, self._bar_index))
                self.submit_order(order)

    fees = request.get("fees") or {"kind": "none"}
    requested_per_unit = _decimal(fees["perUnit"], "fees.perUnit") if fees.get("kind") == "per_unit" else Decimal(0)
    fee_money = Money(requested_per_unit, currency)
    fee_model = PerContractFeeModel(fee_money)
    effective_per_unit = fee_money.as_decimal()
    fee_warnings = []
    if effective_per_unit != requested_per_unit:
        # Money carries the currency's precision, so a sub-cent per-share rate is rounded before
        # any fill is charged. Report the rate the engine actually used; never hide the change.
        fee_warnings.append(
            f"per-unit commission {requested_per_unit} {currency.code} was rounded by the engine to "
            f"{effective_per_unit} (currency precision {currency.precision})"
        )
    seed = int((request.get("fill") or {}).get("seed", 0))

    engine = BacktestEngine(
        BacktestEngineConfig(
            trader_id=TraderId("MERIDIAN-001"),
            logging=LoggingConfig(log_level="ERROR", bypass_logging=True),
        )
    )
    try:
        cash = request["startingCash"][0]
        engine.add_venue(
            venue=venue,
            oms_type=OmsType.NETTING,
            account_type=AccountType.CASH,
            base_currency=currency,
            starting_balances=[Money(_decimal(cash["amount"], "startingCash.amount"), currency)],
            fill_model=FillModel(prob_fill_on_limit=float(PROB_FILL_ON_LIMIT), prob_slippage=0.0, random_seed=seed),
            fee_model=fee_model,
            bar_execution=True,
            # Stated explicitly so a change in an upstream default cannot alter fills silently.
            bar_adaptive_high_low_ordering=False,
            liquidity_consumption=False,
            # Stops already through the market when submitted are refused (the default); Meridian's
            # scenario validation never sends one.
            reject_stop_orders=True,
            # The bar liquidity rule (last print size, then one tick through) is characterised for
            # the top-of-book-only book; state it so an upstream default cannot change it.
            book_type=BookType.L1_MBP,
        )
        engine.add_instrument(instrument)
        engine.add_data(bars)
        engine.add_strategy(ScheduledOrders(ScheduledOrdersConfig(instrument_id=instrument_id, bar_type=bar_type)))
        engine.run()

        fills = []
        for order in engine.cache.orders():
            for event in order.events:
                if type(event).__name__ != "OrderFilled":
                    continue
                bar_index, order_type, limit_price, stop_price, tif = submitted.get(
                    event.client_order_id.value, (None, None, None, None, None))
                fills.append(
                    {
                        "clientOrderId": event.client_order_id.value,
                        "tradeId": event.trade_id.value,
                        "barIndex": bar_index,
                        "orderType": order_type,
                        "timeInForce": tif,
                        "limitPrice": None if limit_price is None else str(_decimal(limit_price, "limitPrice")),
                        "stopPrice": None if stop_price is None else str(_decimal(stop_price, "stopPrice")),
                        "liquiditySide": "maker" if event.liquidity_side == LiquiditySide.MAKER else
                        "taker" if event.liquidity_side == LiquiditySide.TAKER else "none",
                        "eventTimeUtcNanos": str(event.ts_event),
                        "side": "buy" if event.order_side == OrderSide.BUY else "sell",
                        "quantity": str(event.last_qty.as_decimal()),
                        "price": str(event.last_px.as_decimal()),
                        "fee": str(event.commission.as_decimal()),
                        "feeCurrency": event.commission.currency.code,
                    }
                )
        rejected = [
            {"clientOrderId": order.client_order_id.value, "status": order.status_string(),
             "timeInForce": submitted.get(order.client_order_id.value, (None, None, None, None, None))[4]}
            for order in engine.cache.orders()
            if not order.is_closed or order.status_string() != "FILLED"
        ]
        account = engine.cache.account_for_venue(venue)
        ending_cash = {code.code: str(balance.total.as_decimal()) for code, balance in account.balances().items()}
        positions = []
        for position in engine.cache.positions():
            if position.is_open:
                positions.append({"symbol": instrument_request["symbol"], "quantity": str(position.signed_decimal_qty())})
        fills.sort(key=lambda item: (int(item["eventTimeUtcNanos"]), item["clientOrderId"], item["tradeId"]))
        warnings = list(fee_warnings)
        for cancellation in day_cancellations:
            warnings.append(
                f"day order {cancellation['clientOrderId']} submitted at bar {cancellation['barIndex']} was cancelled by the adapter "
                f"after bar {cancellation['expiredAfterBar']}: its session ended (the venue does not expire DAY orders)")
        if rejected:
            warnings.append(f"{len(rejected)} order(s) did not fill completely: {rejected}")
        return _result(
            "completed",
            engine_version,
            fills=fills,
            endingCash=ending_cash,
            positions=positions,
            warnings=warnings,
            effectiveAssumptions={
                "accountType": "CASH",
                "omsType": "NETTING",
                "barExecution": True,
                "fillTiming": "submitted-on-bar-close-fills-at-close",
                "slippageProbability": "0",
                "randomSeed": seed,
                "feeModel": fees.get("kind"),
                "requestedFeePerUnit": str(requested_per_unit),
                "effectiveFeePerUnit": str(effective_per_unit),
                "limitFillModel": LIMIT_FILL_MODEL,
                "probFillOnLimit": PROB_FILL_ON_LIMIT,
                "liquidityConsumption": False,
                "barAdaptiveHighLowOrdering": False,
                "limitTimeInForce": ",".join(sorted({
                    order.get("timeInForce", "gtc") for order in request.get("orders") or [] if order.get("type") == "limit"
                })) or "gtc",
                "dayExpiryModel": DAY_EXPIRY_MODEL,
                "venueDayExpiry": VENUE_DAY_EXPIRY,
                "iocModel": IOC_MODEL,
                "stopMarketFillModel": STOP_MARKET_FILL_MODEL,
                "stopTriggerType": "LAST_PRICE",
                "rejectStopOrders": True,
                "bookType": "L1_MBP",
                "barLiquidityModel": BAR_LIQUIDITY_MODEL,
            },
        )
    finally:
        engine.dispose()


def main() -> int:
    # Library deprecation chatter goes to stderr and is not part of the protocol; silence it so
    # stderr carries only genuine failures for the host to log.
    warnings.simplefilter("ignore")
    try:
        import nautilus_trader

        engine_version = nautilus_trader.__version__
    except ImportError as error:
        _emit(_result("unavailable", None, errors=[f"nautilus_trader is not installed: {error}"]))
        return 3

    if len(sys.argv) > 1 and sys.argv[1] == "--probe":
        _emit(_result("available", engine_version))
        return 0

    try:
        request = json.loads(sys.stdin.read())
    except json.JSONDecodeError as error:
        _emit(_result("rejected", engine_version, errors=[f"request is not JSON: {error}"]))
        return 2
    if request.get("schema") != REQUEST_SCHEMA:
        _emit(_result("rejected", engine_version, errors=[f"expected schema {REQUEST_SCHEMA}"]))
        return 2
    try:
        unsupported = _validate(request)
    except ValueError as error:
        _emit(_result("rejected", engine_version, errors=[str(error)]))
        return 2
    if unsupported:
        _emit(_result("rejected", engine_version, unsupported=unsupported))
        return 2
    try:
        _emit(_run(request, engine_version))
    except Exception as error:  # noqa: BLE001 - every failure must surface as a result document
        _emit(_result("failed", engine_version, errors=[f"{type(error).__name__}: {error}"]))
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
