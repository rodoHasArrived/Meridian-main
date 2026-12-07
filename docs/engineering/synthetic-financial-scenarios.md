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

## Worlds

`SyntheticWorld` (`tests/Shared/SyntheticFinance/SyntheticWorld.cs`) is the replayable unit the
portfolio consumers run: opening cash, a daily financing rate, sessions, an ordered activity
timeline and the marks published at each close. `SyntheticWorld.FromScenario` turns a generated
scenario into a world (origin `generated:<scenario digest>`); hand-written worlds live in
`SyntheticCanonicalWorlds` with their arithmetic in the source (origin `hand-calculated:<name>`).
`ContentDigest()` is a SHA-256 of the world's canonical inputs, so a faulted world and its clean
original are distinguishable and a world rebuilt from source can be shown identical.

`SyntheticFinancingAccrual` adds one day of margin financing: a negative cash balance grows by
`cash × daily rate`, compounding on the next accrual. The oracle implements it independently and
reports `TotalFinancing`.

### World A — leveraged equity (hand-calculated)

`SyntheticCanonicalWorlds.LeveragedEquity()`; USD 100,000 opening cash, financing at 1 bp a day
(3.65% a year on 365 days, chosen so every charge is exact).

| Step | Event | Cash after |
|---|---|---|
| 1 | Buy 1,000 `ZZSYN910` @ 120, commission 100 | −20,100 (margin debit) |
| 2 | Dividend 0.50 × 1,000 | −19,600 |
| 3 | One financing day: 19,600 × 0.0001 = 1.96 | −19,601.96 |
| 4 | Sell 200 @ 130, commission 20 | 6,378.04 (debit repaid) |

Close at 125: 800 shares, FIFO basis 96,000, market value 100,000, equity 106,378.04. Bridge:
realised 2,000 + unrealised 4,000 + dividend 500 − commissions 120 − financing 1.96 = 6,378.04.
Meridian's simulated brokerage finances through the negative cash balance, so borrowing and
repayment are the debit opening and the sale closing it; there is no separate loan record. The
financing convention is the simulated account's, not any real lender's.

`SyntheticLeveragedWorldTests` checks the oracle against those figures, then steps the real
`SimulatedPortfolio` and ledger through each prefix of the timeline and requires the cash and
margin path above, a clean ledger-integrity result, one 1.96 margin-interest journal and 2,000 of
realised FIFO gain.

## Fault injection and detection coverage

`SyntheticFaultInjector` (`tests/Shared/SyntheticFinance/SyntheticFinancialFaults.cs`) applies one
named fault to a world's inputs. Targets are chosen deterministically and only where the fault has
an economic effect; duplicated deliveries keep their fill or corporate-action id, as a real
redelivery would. Faults change test inputs only; no production path is altered.

`SyntheticWorldHarness` runs the faulted world through the real portfolio and ledger, collects
production control findings (`BacktestLedgerIntegrityValidator` via `TakeSnapshot`, unbalanced
journals, ledger versus portfolio cash), and compares the book with the clean world's oracle
expectation. The outcome is one of `Prevented` (input refused), `DetectedByProductionControl`,
`DetectedByIndependentExpectation` (controls clean, books self-consistent but wrong) or `Undetected`.

Recorded outcomes (pinned in `SyntheticLeveragedWorldTests.ExpectedOutcomes` and
`SyntheticFaultDetectionCoverageTests.ExpectedOutcomes`; the generated map holds on 8 seeds):

| Fault | Relationship broken | World A | Generated worlds |
|---|---|---|---|
| Duplicate fill delivery (same fill id) | one execution, one effect | independent expectation | independent expectation |
| Dropped fill | every execution reaches the book | independent expectation | independent expectation |
| Duplicate dividend delivery (same action id) | one entitlement, one payment | independent expectation | independent expectation |
| Missing dividend | every entitlement is paid | independent expectation | independent expectation |
| Duplicate split delivery (same action id) | one action, one transformation | not applicable | independent expectation |
| Commission sign inverted | commission is a charge | **production control** | **production control** |
| Stale final mark | valuation uses the as-of close | independent expectation | independent expectation |
| Misidentified instrument | fill booked to the instrument executed | not applicable | independent expectation |
| Duplicate financing accrual | one charge per day | independent expectation | not applicable |
| Missing financing accrual | every financed day is charged | independent expectation | not applicable |

What this shows: the ledger-integrity control proves the ledger agrees with the portfolio, not that
the portfolio is right. Duplicated, dropped and misrouted inputs leave both in agreement, so only
an independent expectation catches them. Duplicate fills and asset-event deliveries are not
de-duplicated by `SimulatedPortfolio.ProcessFill` / `ApplyAssetEvent` (the canonical
corporate-action path is). A negative commission is accepted by `ProcessFill` and credited to cash,
while the ledger posts commission only when positive; the integrity check reports that
disagreement. A changed outcome fails the pinned test, which is the signal to update the map.

Set `MERIDIAN_SYNTHETIC_ARTIFACT_DIR` and run
`SyntheticFaultDetectionCoverageTests.CoverageMap_RendersEveryDetection_WithTheSyntheticBanner` to
write the map, with first evidence per fault, as Markdown.

### Explicit assumptions

- No holiday calendar: every weekday is a session.
- Prices are a bounded integer-basis-point walk, not a calibrated or statistically validated model.
- A dividend does not move the price on its ex-date; ex, record and pay dates coincide; no withholding.
- Fills settle immediately; commission is a separate cash outflow kept out of securities basis.
- No shorts, multi-currency, accrued interest or fractional entitlements are generated.
- Generated scenarios carry no financing; financing appears only in hand-written worlds.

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
- `tests/Meridian.Backtesting.Tests/SyntheticFinance/SyntheticLeveragedWorldTests.cs` runs World A
  and its eight applicable faults, with hand-worked faulted figures (for example a duplicated
  dividend gives 6,878.09 cash because the smaller debit also costs 0.05 less financing).
- `tests/Meridian.Backtesting.Tests/SyntheticFinance/SyntheticFaultDetectionCoverageTests.cs` runs
  every fault on 8 generated seeds against the pinned coverage map, and checks injection is
  deterministic and keeps delivery identities.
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
- `SimulatedPortfolio.ProcessFill` accepts a negative commission; cash and ledger then disagree
  and only the ledger-integrity check reports it (see the coverage map above).
- `SimulatedPortfolio.AccrueDailyInterest` debits each day's margin interest to cash, so a year
  at 6% on 50,000 costs about 3,091.57, not the 3,000 of simple interest.

## See also

- [Synthetic treasury and fixed-income worlds](synthetic-treasury-worlds.md) — contractual bond
  cash flows, native-currency funding ladders and a pinned treasury fault-coverage map.
