# External engine workers

`nautilus_worker.py` runs one deterministic bar backtest on the unmodified, operator-installed
[NautilusTrader](https://github.com/nautechsystems/nautilus_trader) package (LGPL-3.0-or-later).
Meridian starts it per run through `NautilusWorkerClient` inside its `ContainedProcess` boundary,
writes one `meridian.engine-run-request/v1` JSON document to stdin and reads one
`meridian.engine-run-result/v1` document from stdout.

```bash
python -m venv .venv-nautilus && .venv-nautilus/bin/pip install -r tools/interop/requirements-nautilus.txt
export MERIDIAN_NAUTILUS_PYTHON=$PWD/.venv-nautilus/bin/python
dotnet run --project src/Meridian -- --cross-engine-check --output artifacts/cross-engine
```

The worker accepts only what it can run faithfully (one cash equity, one currency, whole-share
market orders and limit and stop-market orders on the price grid, per-unit or no commission,
zero slippage) and rejects everything else with an explicit `unsupported` list. It fixes and
declares the limit execution settings (`prob_fill_on_limit=1`, no liquidity consumption, no
adaptive high/low ordering) and reports each fill's order type, limit price and maker/taker side.
Stop-limit orders are refused: NautilusTrader 1.231.0 stop-limit fills on bars were observed outside
the bar's traded range (pinned by `StopLimitObservationTests` in `tests/scripts/test_nautilus_worker.py`).
It also fixes `book_type=L1_MBP` and declares its bar liquidity model: a market order larger than
the bar's last trade print fills that print at the close and the rest one tick through it. Limit
and stop orders larger than a quarter of a bar's volume are refused.
Limit and stop-market orders may be day orders on daily bars, and limit orders may be
immediate-or-cancel. NautilusTrader 1.231.0's simulated venue never expires a DAY order, so the worker
cancels each one itself after the first session following its submission and says so in a warning
(`dayExpiryModel`); IOC orders are left to the venue, which judges them once at submission
(`iocModel`). `TimeInForceObservationTests` pins both venue behaviours.
Use `--cross-engine-check --scenario limit-ladder|stop-market-ladder|stop-limit-ladder|thin-liquidity|time-in-force-ladder`
(optionally `--native-max-participation 0.10`) to compare fills across engines. It reports the commission rate NautilusTrader actually applied, which
can differ from the requested rate because NautilusTrader rounds `Money` to currency precision.

See [docs/integrations/external-engine-interop.md](../../docs/integrations/external-engine-interop.md).

## LEAN exchange hours

`extract_lean_market_hours.py` selects LEAN's US equity entry from `market-hours.json` into the reference
file embedded in `Meridian.Platform`. It never edits a date or time. `--check` verifies the embedded file
against a LEAN checkout. To compare Meridian's calendar with any LEAN file without changing the embedded
one, use `dotnet run --project src/Meridian -- --calendar-check --lean-market-hours <file>`.
