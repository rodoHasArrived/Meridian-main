# Synthetic financial scenarios

**Status:** active
**Placement:** supporting
**Owner:** core-team
**Reviewed:** 2026-12-07

`tests/Shared/SyntheticFinance/` generates seeded, financially coherent test environments and
an independent expected outcome for each one. It is shared test source (compiled into
`Meridian.Backtesting.Tests` and `Meridian.Tests` through `<Compile Include>`), not a product
assembly. All output is synthetic: symbols carry the reserved `ZZSYN` prefix, the manifest and
every failure package start with a `SYNTHETIC DATA` banner, and nothing reads real accounts,
providers, credentials or databases.

## What one scenario contains

| Part | Type | Notes |
|---|---|---|
| Effective configuration | `SyntheticScenarioSpec` | Seed, start date, sizes, opening cash, commission, split/dividend switches, fault plan. Size limits are enforced (`MaxSessions`, `MaxInstruments`, `MaxTrades`). |
| Instruments | `SyntheticInstrument` | USD, share-denominated, multiplier 1. Regimes cycle uptrend, downtrend, flat and volatile, so losing and flat holdings are always present. |
| Reference observations | `SyntheticBar` | Weekday sessions, raw price basis, whole cents, `Low ≤ min(Open, Close) ≤ max(Open, Close) ≤ High`, positive volume. A 2:1 split divides every later price. |
| Secondary observations | `SyntheticBar` | Copy of the reference with only the planned faults applied. |
| Fault plan and expected discrepancies | `SyntheticFaultPlan`, `SyntheticPlannedDiscrepancy` | Material disagreements (default 150 bp), one-cent rounding differences, missing observations (unavailable, never zero). Each carries its absolute and relative size against the designated reference close. |
| Activity | `SyntheticTrade`, `SyntheticSplit`, `SyntheticCashDividend` | Long-only, fully funded fills priced inside that session's high–low range; corporate actions apply before the session's fills. |
| Independent expectation | `SyntheticPortfolioOracle` | Cash, positions, FIFO open basis, marks, commissions, dividends, realised gross. Shares no code with the portfolio, ledger or lot engines. |
| Manifest | `SyntheticScenarioManifest` | Generator version, effective spec, counts and SHA-256 digests of each canonical artifact. |

### Explicit assumptions

- No holiday calendar: every weekday is a session.
- Prices are a bounded integer-basis-point walk, not a calibrated or statistically validated model.
- A dividend does not move the price on its ex-date; ex, record and pay dates coincide; no withholding.
- Fills settle immediately; commission is a separate cash outflow kept out of securities basis.
- No shorts, multi-currency, accrued interest or fractional entitlements are generated.

## Reproducibility contract

The generator reads no clock, culture, time zone or global random state. It uses its own
SplitMix64 stream (`SyntheticRandom`) rather than `System.Random`, and derives an independent
stream per stage so a change to one stage does not shift the others. Equal spec plus equal
`SyntheticScenarioSpec.GeneratorVersion` gives equal digests. A pinned digest
(`SyntheticScenarioGeneratorTests.CanonicalScenario_MatchesItsPinnedDigest`) catches any change
in output; when output changes on purpose, bump `GeneratorVersion` and re-pin.

## Consumers

- `tests/Meridian.Backtesting.Tests/SyntheticFinance/SyntheticPortfolioScenarioTests.cs` replays
  40 seeds (plus a 504-session, 12-instrument, 1,500-trade case) through the real
  `SimulatedPortfolio` and its double-entry `Ledger`, then requires exact agreement with the
  oracle on cash, positions, open basis and equity, balanced journals, ledger cash, and a clean
  `BacktestLedgerIntegrityValidator` result.
- `tests/Meridian.Backtesting.Tests/SyntheticFinance/SyntheticFinanceReferenceFixtureTests.cs`
  holds hand-calculated cases: purchase with commission (10,000 → 7,995 cash, 9,995 equity),
  a balanced 2,000 journal and a rejected unbalanced one, a 2:1 split that keeps 4,000 basis and
  is not applied twice, margin financing, and checkpoint replay without duplicated fills.
- `tests/Meridian.Tests/Infrastructure/Providers/SyntheticProviderDisagreementTests.cs` feeds the
  two provider histories to `CrossProviderValidator` and expects exactly the planned material
  disagreements, with rounding differences and missing observations not counted.

## Reproducing a failure

A failing seeded case writes a package (banner, reproduction line, manifest, failure message)
to `MERIDIAN_SYNTHETIC_ARTIFACT_DIR`, or to `synthetic-finance-failures/` beside the test
assembly. The writer only creates new files. To rerun one seed:

```bash
MERIDIAN_SYNTHETIC_SEEDS=102947 dotnet test tests/Meridian.Backtesting.Tests/Meridian.Backtesting.Tests.csproj \
  --filter "FullyQualifiedName~GeneratedActivity_ReconcilesPortfolioLedgerAndOracle"
```

`MERIDIAN_SYNTHETIC_SEEDS` takes a comma-separated list and replaces the default seeds of every
seeded theory that reads it.

## Known behaviour surfaced by the fixtures

- `SimulatedPortfolio.ProcessFill` does not de-duplicate on `FillId`; idempotent recovery is the
  caller's responsibility (the checkpoint-replay fixture models it with an acknowledged-fill set).
  The canonical corporate-action path does de-duplicate by action id.
- `SimulatedPortfolio.AccrueDailyInterest` debits each day's margin interest to cash, so a year
  at 6% on 50,000 costs about 3,091.57, not the 3,000 of simple interest.

## See also

- [Synthetic treasury and fixed-income worlds](synthetic-treasury-worlds.md) — contractual bond
  cash flows, native-currency funding ladders and a pinned treasury fault-coverage map.
