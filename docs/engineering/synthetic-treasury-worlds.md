# Synthetic treasury and fixed-income worlds

**Status:** active
**Placement:** supporting
**Owner:** core-team
**Reviewed:** 2026-12-07

`tests/Meridian.Tests/SyntheticFinance/Treasury/` holds small, replayable treasury worlds. Each one
runs through three production services in-process, and an independent oracle states what the
result should be. This is test code only; no production path changes. It complements the
equity and portfolio scenarios in [synthetic financial scenarios](synthetic-financial-scenarios.md).

All data is synthetic. Identifiers carry the reserved `ZZSYN` prefix, institutions are named
"ZZSYN … (synthetic)", and every manifest starts with a `SYNTHETIC DATA` banner. Nothing reads a
real account, provider, credential or database. Nothing can submit an order, transfer or journal.

## What one world contains

| Part | Type | Notes |
|---|---|---|
| World | `SyntheticTreasuryWorld` | Name, spec version, origin, analysis start, horizon. `ContentDigest()` is a SHA-256 of the canonical inputs. `Manifest()` is the readable replay record. |
| Opening cash | `SyntheticOpeningCash` | Settled cash in one currency at one synthetic institution, with an optional minimum reserve. |
| Holdings | `SyntheticFixedRateHolding` | Long fixed-rate 30/360 holdings with explicit principal repayments. `ToContract()` produces the production `ContractualCashFlowContract`. |
| Obligations | `SyntheticObligation` | Payments in their own currency. A null amount means unavailable, not zero. |
| Expectation | `SyntheticTreasuryOracle` | Coupons, principal, monthly ladders, shortfalls. It shares no code with the engines under test. |
| Actual | `SyntheticTreasuryHarness` | Runs `ContractualCashFlowEngine`, then `AssetLiabilityEngine`, then `TreasuryCashBasis`. `Differences(...)` lists every mismatch as a readable line. |

The harness owns one step itself: it turns projected cash-flow events into ALM asset receipts,
keeping the same interest/principal split. In production, `AssetLiabilityAnalysisService` takes
receipts from the bond workflow model instead, so this world does not exercise that link.

The oracle's scope is deliberately narrow. It supports only:

- whole-month 30/360 coupon periods, so each accrual fraction is exactly `PaymentMonths / 12`;
- repayments on coupon dates;
- monthly buckets from the first of a month.

It refuses anything else rather than approximating.

## Canonical worlds (hand-calculated)

| World | Inputs | Expected |
|---|---|---|
| B, fixed-income cash flow | USD 1,000,000 at 6%, semiannual 30/360. 100,000 is repaid with the first coupon. Opening cash 50,000. | Coupon 30,000, then 27,000 on 900,000. Principal 100,000, then 900,000. Cash is 180,000 at the 2027-12-31 horizon, and 207,000 with the second coupon, before redemption. |
| D, multi-currency funding | USD 100,000 and EUR 40,000 held. USD 30,000 and EUR 55,000 due. | USD has 70,000 left. EUR is 15,000 short. The USD cash basis stays 100,000 and EUR is shown separately, not converted. |
| H, resource contention | USD 100,000 shared. A 70,000 and B 50,000 due in the same month. | Each obligation fits alone. Together they are 20,000 short. |
| B+H, funded obligations | World B's bond funds 170,000 due in September and 20,000 due in November. | Cash runs 180,000 → 10,000 → −10,000, a shortfall from November, then 917,000 after the January receipts. |

## Generated variations

`SyntheticTreasuryWorldGenerator.Generate(seed)` builds USD/EUR worlds inside the oracle's scope.
It uses the shared SplitMix64 `SyntheticRandom`, with one stream per stage. Eight default seeds
run three properties:

- **Differential:** production agrees with the oracle exactly.
- **Conservation:** closing liquidity per currency equals opening cash, plus receipts inside the
  horizon, minus obligations inside the horizon. Principal received in total equals face.
- **Metamorphic:** three changes must leave the ladder unchanged:
  - reordering obligations;
  - splitting an obligation into two same-day instalments with the same total;
  - adding a EUR obligation, which must not move the USD ladder.

To rerun particular seeds, set `MERIDIAN_SYNTHETIC_SEEDS` (comma-separated). Every failure message
includes the world manifest:

```bash
MERIDIAN_SYNTHETIC_SEEDS=4217 dotnet test tests/Meridian.Tests/Meridian.Tests.csproj \
  --filter "FullyQualifiedName~SyntheticFinance.Treasury"
```

Catalog digests and one generated digest are pinned. If output changes on purpose, bump
`SyntheticTreasuryWorld.CurrentSpecVersion` or `SyntheticTreasuryWorldGenerator.GeneratorVersion`
and re-pin.

## Fault detection coverage

`SyntheticTreasuryFaults.Classify` runs the clean world and the faulted world. If production
refused the faulted inputs, the outcome is `Prevented`. If it raised a new finding (a blocker, an
incomplete ladder or a ladder issue), the outcome is `DetectedByProductionControl`. If it raised
nothing new but the result disagrees with the clean world's oracle, the outcome is
`DetectedByIndependentExpectation`. Otherwise the outcome is `Undetected`. The map is pinned in
`SyntheticTreasuryFaultCoverageTests` and was observed on 2026-12-07:

| Fault | Relationship broken | Where it is caught |
|---|---|---|
| Coupon rate entered as percent (6 for 0.06) | coupon = face × rate × accrual | independent expectation only |
| Duplicate principal repayment | principal is repaid once per scheduled entry | independent expectation only |
| Dropped first coupon receipt | every receipt reaches the ladder | independent expectation only |
| Unavailable obligation amount | unknown is never zero | production: ladder incomplete |
| Duplicate obligation delivery | each obligation is paid once | production: profile refused (prevented) |
| Obligation currency mislabelled | each currency is funded only by itself | independent expectation only |
| Opening cash double-counted | one opening observation per currency | production: ladder incomplete |

### Known behaviour surfaced

- `ContractualCashFlowEngine` accepts a fixed rate of 6.0 (600%) without a blocker. Rates are
  fractions by contract, but nothing bounds them.
- A principal schedule with the same date twice is summed, not refused. The engine refuses only an
  overpayment beyond outstanding face.
- `AssetLiabilityEngine` refuses a repeated obligation id. It also marks a currency incomplete
  when an amount is unknown or when a currency has more than one opening row.

These findings are recorded, not changed. Bounding rates or refusing repeated schedule dates
would be a Level 2 change to a calculation contract.
