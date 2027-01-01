# Backtests on a Frozen Dataset

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-13

A **research working set** records hashes of the market-data files on this host. Before a run,
the host verifies the requested partitions against the manifest. It reads those files in place.
Keep a backup and avoid changes during replay. Sealing alone cannot prevent writes or deletion.

The seal covers market-data partitions only. The run also reads corporate actions, stored
dividends and Security Master records (identities and tick sizes), and those are **not** sealed.
A difference between two runs on the same working set can still come from those inputs. Use the
Strategy Builder **Reproduce** result, which names them, or set `useStoredDividends` and
`corporateActions` the same way and compare the reference data before attributing a difference to
the strategy or the engine.

## Current state

**Browser workstation.** **Data › Storage** has a **Research working sets** panel that lists, seals,
verifies and retires working sets. In the Strategy Builder, the **Research backtest** card has a
**Data basis** field. Choose **Live data root** or one of the active working sets there. The field
warns when the definition names a symbol outside the set, when the run dates fall outside the
set's dates, or when the set was sealed for a subset of event types. **Use the working set's dates**
fills the run window from the set. Each completed run has a **Data basis** section that names what the run
read:
- **Live data root**, which can change between runs; or
- the working set, with its dataset identity, when it was sealed, how many partitions the host
  verified before the run, any coverage gaps, and usage rights.

Parameter sweeps, walk-forward and cost-sensitivity studies reuse the backtest settings, so they
read the same working set.

**Desktop app.** It cannot choose a working set yet.

The host is still the only authority. The browser checks only explain in advance why the host
would refuse a run. The host re-checks the id, symbols and dates, and re-hashes every sealed
file, when the run starts. The steps below use the HTTP API, which is what both screens call.

## Prerequisites

- An authenticated workstation host. See [Operator Preflight](preflight-checklist.md).
- `ManageStorage` to seal or retire a working set. `ViewHistoricalData`, `ViewStrategies` or
  `ManageStorage` to list, read or verify one.
- `ManageStrategies` to run a Strategy Builder backtest, and `ViewStrategies` or `ManageStrategies`
  to read a saved definition.
- Stored data for every symbol and date in the window. Backfill first if needed; see
  [Provider Backfill Operations](provider-backfill-operations.md).

## Procedure

### 1. Seal a working set

`POST /api/storage/working-sets`:

```json
{
  "name": "large-cap-h1-2024",
  "symbols": ["AAPL", "MSFT"],
  "from": "2024-01-02",
  "to": "2024-06-28",
  "purpose": "Momentum study baseline"
}
```

`purpose` is optional. Leave `eventTypes` out for a working set you will backtest against. The run
check verifies every event type stored for the symbols and dates, so a set sealed for one event
type (for example `["Trade"]`) is refused as unsealed when bars or other types are also stored.
If only bars are stored, a trade-only seal fails outright because nothing matches. Dates are
`yyyy-MM-dd`. The rules are:
- the name has at most 120 characters;
- there are between 1 and 500 symbols;
- `from` is not after `to`, and the window is at most 3,660 days;
- `to` is before the current UTC day, so today's still-changing data is never sealed.

A success returns `201` with the manifest. Keep its `workingSetId` (`ws-` followed by 32 hex
characters) and `datasetIdentity`.

| Refusal | Meaning |
| --- | --- |
| `400` | The request breaks one of the rules above. |
| `422` | Nothing stored matches the selection, or it would seal more than 100,000 partitions. |
| `409` | A storage error occurred. Nothing was kept. |
| `403` | No operator identity on the session. |
| `503` | The working-set store is not registered on this host. |

### 2. Verify before use

`POST /api/storage/working-sets/{workingSetId}/verify` re-hashes the sealed files without changing
anything. The integrity is `Intact`, or `Changed` with lists of missing, modified and unsealed
files (each list capped at 200 entries). A changed working set cannot be used for a run.

### 3. Run the backtest against it

Fetch the strategy with `GET /api/workstation/strategy/builder/definitions/{definitionId}` and
copy its `definition` object unchanged. Then call
`POST /api/workstation/strategy/builder/run-backtest` with a body of this shape:

```text
{
  "definition": <the definition object from the previous call>,
  "from": "2024-01-02",
  "to": "2024-06-28",
  "workingSetId": "ws-0123456789abcdef0123456789abcdef"
}
```

`definition`, `from` and `to` are required. Cost fields default to 5 basis points of slippage and
0.005 per share of commission with a 1.00 minimum. The endpoint rejects unknown JSON properties.

The engine refuses the run, and the endpoint answers `400` with "Research working set check
failed: …", in any of these cases:
- the working set is unknown, malformed or retired;
- the definition has no symbols, or names a symbol outside the set;
- the dates fall outside the set;
- a sealed partition of any event type is missing, modified or unsealed;
- a symbol would resolve to a successor through a stored rename.

### 4. Read the evidence

A successful response has a `workingSet` object with these fields:
- `workingSetId`, `name` and `datasetIdentity`;
- `sealedAtUtc` and `verifiedAtUtc`;
- `partitionsVerified`;
- `coverageGaps`: symbols with weekdays that have no sealed partition. This is informational and
  does not refuse the run. Treat a gap as missing data, not as a day with no trading.
- `usageRights`, currently `NotEstablished`.

The Strategy Builder route returns results without keeping a run. To keep the result, record it as
research evidence from the Strategy Builder. Its **Reproduce** action reruns it later and reports
`Reproduced`, `Diverged` or `CouldNotRun`.

### 5. Retire it when no longer needed

`POST /api/storage/working-sets/{workingSetId}/retire` with `{"reason": "..."}` (at most 1,000
characters). The host retains the manifest as evidence. Retirement prevents new runs and ends the
set's own protection. A retained backtest or Strategy Builder study can still protect the same
partitions. Check the [retention preview](market-data-retention.md#before-a-retention-run) for
`retained-working-set:<id>`. Retiring an already retired set leaves it unchanged.

## How a retained run records its dataset

A retained backtest that reads a sealed working set includes the set's `datasetIdentity` in its
input hash (`meridian.strategy-run-input.v7`). Two runs with the same inputs but different sealed
data therefore have different hashes. The run store refuses a run whose hash omits its sealed
dataset, and refuses to change or remove the identity later. Runs without a sealed dataset keep
their existing hashes.

The run list has a **Market data** column for backtests. The desktop app shows the same text in
the selected run's context line.

| Value | Meaning |
| --- | --- |
| **Sealed** | The input hash includes the identity of a sealed working set, or of the content-hashed snapshot that a Strategy Designer replay retains. |
| **Mutable** | The run read stored data that can change afterwards. It is not reproducible by construction. |

Paper and live runs read a feed, so the column does not apply to them. **Sealed** covers market
data only. Security Master and corporate-action inputs have their own fingerprint in the run detail.

What can record a sealed run today:

- **Strategy Designer** replays are always **Sealed**.
- **Backtest Studio** requests that name a working set are **Sealed**. The host records the identity
  when the run starts. If the engine's result does not report the same identity, the run ends as
  failed. No workstation screen sends these requests yet.
- **Quant Lab** scripts cannot select a working set, so their runs are **Mutable**.
- **Strategy Builder** keeps its own evidence, described above, and does not add to the run list.

A run started on a sealed set that did not complete shows the set it was started on. Only a
completed run shows that the engine verified it.

## What this establishes

Verification shows that the requested files matched their recorded hashes at check time.
Before comparing runs, check each of the following.

- Did the files change between verification and replay?
- Did corporate actions, dividends or Security Master records change?
- Is the data complete and accurate?
- Are the corporate-action adjustments correct?
- Do you have permission to use the data? The manifest records `usageRights` as `NotEstablished`.

Check data quality and provider terms separately.

## Exact Parquet market-data exports

The export manifest describes derived artifacts. Keep the original working-set seal separately for replay.

Use the `python-pandas` profile with the manifest and loader enabled. Choose a fresh
output directory. Keep the Parquet files, `lineage_manifest.json` and `load_data.py`
together. Install pandas and PyArrow in an isolated environment. From that directory run

```python
from load_data import load_trades, load_quotes

trades = load_trades("SPY")
quotes = load_quotes("SPY")
print(trades.dtypes)
```

Omit the symbol to select all admitted symbols. The default request includes Trade and
BboQuote. The quote loader also admits Quote if explicitly exported. Historical and
option events stay separate. A combined export still produces one file per event type.
Symbol selection uses the effective symbol in combined files. Each split file has one
effective symbol. The loader treats symbols literally and preserves the row's original
provider symbol.

### What the export guarantees

- The storage partition must identify a known event. Declared row Type, EventType,
  payload kind and effective symbol must agree with that partition. The effective
  symbol is CanonicalSymbol when supplied and Symbol otherwise. Rows without event labels
  inherit the partition identity. Check upstream classification before using these
  data for financial decisions.
- Top-level JSON numbers are written as DECIMAL(38, s). The largest fractional
  scale in each column determines s. No binary floating-point conversion or rounding
  occurs. Missing values remain null. Text stays text, including identifiers with
  leading zeros. Nested JSON stays JSON text. Extracting numbers from it requires
  a separate exact parser.
- The generated loader checks listed paths, size, SHA-256, row count, event, symbol
  and partition metadata. It widens decimal scales only when every selected value fits.
  Keep Arrow-backed pandas types through subsequent processing. Converting to float
  can discard digits. Checksums require a trusted manifest and loader.
- Exact representation does not establish completeness, common units, consistent
  price bases, currency, usage rights or suitability for accounting. Validate those
  independently. The writer buffers a partition and the loader holds selected tables
  in memory. Bound export dates and symbols accordingly.

### Recovering from a refusal

For missing or conflicting identity, check the source partition and event envelope.
For a mixed, duplicate or untyped all-null column, inspect the source schema.
For precision or scale overflow, retain the original JSONL and select compatible
partitions. Avoid rounding inputs to force admission. Existing historical price-basis
requirements still apply. A failed export rolls back staged data files.

A missing match raises FileNotFoundError. A checksum, schema or membership failure
requires a fresh export from trusted sources. Legacy Parquet files lack the exact
profile and may already have lost digits. Disabling the manifest also suppresses
generation of the Parquet loader.

### Reproduce native checks

Use a new directory for each run. The probe uses synthetic data only.

```sh
dotnet run --project benchmarks/Meridian.ParquetExport.Probe -- /tmp/meridian-exact
python benchmarks/Meridian.ParquetExport.Probe/verify_interop.py /tmp/meridian-exact
```

The probe compares 2,000 signed 38-digit values with Python Decimal and checks
2,000 half-even division cases, decimal averaging and a synthetic VWAP with
DuckDB.NET 2.0.1. For the two fixture trades, the sum of consideration fits
DECIMAL(30,2) and total quantity fits DECIMAL(18,0). Declaring those bounds gives
100.005000 at scale six. Using the full DECIMAL(38,2) sum directly requires 42
digits and DuckDB rejects it. Re-establish bounds and scales before using any
other population. A narrower cast can round or overflow. The probe is a conformance
example and does not authorize a production pricing calculation.

## Market files in the SQL workbench

Run `SELECT symbol, event_type, date, path FROM meridian_files ORDER BY date DESC` to find available
partitions. Use an exact path from the result with `read_json_auto` or `read_parquet`. Each query
uses the current storage catalog. The workbench excludes missing, changed, linked and unrecognized
entries. If a partition is absent, refresh the storage catalog after the writer has finished.
For an existing seeded demo, rerun the seed command to index its trade partitions.

An empty catalog still permits calculations and decimal recipes. No file is authorized by its
location under the storage root alone. Use the authorized accounting and reporting exports for
governed records. Keep the market store and its catalog writable only by trusted processes.
The workbench checks file metadata at query start and does not freeze the underlying dataset.

## Decimal recipes in the SQL workbench

Open **Data → SQL query → Query library → Browse decimal recipes**. Selecting a
recipe replaces the editor text. Review it before choosing **Run query**. All
examples start with synthetic inputs. To see the same catalog from a Meridian
DuckDB session, run

```sql
SELECT recipe, policy, example_sql FROM meridian_recipes ORDER BY recipe
```

| Recipe | Inputs and limits | Expected synthetic result |
| --- | --- | --- |
| Unit cost | One exact DECIMAL(30,8) amount, a currency code and a positive whole share count fitting DECIMAL(18,0) | 3.333333 |
| Average price | One observation per trade with equal weight, using DECIMAL(18,8) prices | 100.00000000 |
| Volume-weighted price | The same trades weighted by whole shares, each quantity fitting DECIMAL(12,0) and total volume fitting DECIMAL(18,0) | 100.005000 |

DuckDB 2.0.1 uses half-even rounding for these native calculations. The simple
average retains eight places. Division rounds to six. The VWAP numerator keeps
eight fractional places throughout multiplication and summation. Results are
analytical estimates at those scales. The workbench retains the submitted SQL
and projects decimals as exact text.

### Using admitted data

Replace only the input relations before the `checked` clause. Keep amounts,
prices and quantities as DECIMAL, INTEGER or BIGINT from ingestion onward.
Avoid casts that could hide an earlier conversion to floating point or truncate
digits. For unit cost, verify the amount and shares refer to the same holding.

For either trade recipe, use a verified Trade population from the exact Parquet
workflow above. Supply the independently reconciled record count in `expected`.
Map each trade to a unique text ID, a single symbol, event type `Trade`, one
uppercase three-letter currency, unit `share`, basis `Raw`, positive price
and positive whole quantity. Verify currency identity, timestamps, cancellations,
units, price basis and the trade IDs against source records. A count alone cannot
detect a substituted observation. Stop when a required declaration is unavailable.

Empty or incomplete populations, repeated IDs, mixed currencies or symbols,
quotes, adjusted prices, nulls, fractional shares and values that cannot fit
exactly fail the calculation. Check the source and reconcile the population
before retrying. The templates are editable. Changing the checks changes the
guarantees. They do not authenticate files or certify accounting results.

## Related references

- [Research Working Sets in the storage design](../architecture/storage-design.md#2b-research-working-sets-for-offline-research-implemented)
  for manifest layout and retention.
- [Backtest Preflight and Stage Telemetry](../reference/backtest-preflight-and-stage-telemetry.md)
  for the checks that run before the working-set check.
- [Common Workflows: Run a backtest](../start/common-workflows.md#4-run-a-backtest).
