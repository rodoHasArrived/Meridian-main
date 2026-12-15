# Exact Parquet market-data exports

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
Symbol selection uses the row's Symbol in combined files. Each split file has one
symbol. The loader treats symbols literally.

## What the export guarantees

- The storage partition must identify a known event. Declared row Type, EventType,
  payload kind and Symbol must agree with that partition. Rows without event labels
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

## Recovering from a refusal

For missing or conflicting identity, check the source partition and event envelope.
For a mixed, duplicate or untyped all-null column, inspect the source schema.
For precision or scale overflow, retain the original JSONL and select compatible
partitions. Avoid rounding inputs to force admission. Existing historical price-basis
requirements still apply. A failed export rolls back staged data files.

A missing match raises FileNotFoundError. A checksum, schema or membership failure
requires a fresh export from trusted sources. Legacy Parquet files lack the exact
profile and may already have lost digits. Disabling the manifest also suppresses
generation of the Parquet loader.

## Reproduce native checks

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
