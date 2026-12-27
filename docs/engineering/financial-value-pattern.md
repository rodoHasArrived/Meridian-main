# Financial values and Amount passports

**Status:** active
**Placement:** supporting
**Owner:** Workstation Shell and UX
**Reviewed:** 2026-11-21

`FinancialValue` is the browser entry point for a financial value, its source condition,
and optional exact scoped Amount passport. New consumers should use this component rather
than attach an independent evidence interaction to formatted text.

Pass retained decimal text where available. The formatter and trial-balance presentation
sum decimal coefficients with `BigInt`; decimal strings never pass through `Number`.
Presentation rounding is half away from zero and follows the shared
`CurrencyMinorUnits` rules. Unit quantities should pass their retained precision explicitly.
Legacy numeric reads remain supported but cannot recover precision already lost in transit.

`value: null` renders **Not recorded**, distinct from numeric zero. Use `not-applicable`
only when the source establishes that condition. Conditions must come from source-backed
assessment, never from the presence of a value. Omitted conditions render **Unavailable**
with an explanation. Mark eligibility is not reconciliation or accounting approval.

`FinancialValueConditionGroup` can explain missing condition evidence once for a bounded table or
comparison. Each affected value keeps its condition in its accessible name, its own reason and its
matching passport. Other conditions stay visible per value. Enable the group notice only when that
scope contains values without condition evidence; the notice must not imply that known conditions
are missing or that values are verified.

A passport requires an exact `LedgerAmountSelection` identifying retained subject, fund,
book, period, amount, and currency. The displayed value and currency must match the selection
before a trigger is enabled; the existing shared proof drawer revalidates returned scope and
retained evidence. Record links, symbols, account labels, and equal amounts cannot establish
an amount binding. Existing record-level Number Passports remain explicitly unverified.

The Holdings and trial-balance reads expose additive exact fields alongside compatible
display/numeric fields. Trial-balance row passports bind the full authenticated accounting scope,
highest immutable journal sequence, row/dimension identity, population digest, and exact contributor
IDs. Opening the passport reproduces that checkpoint through the canonical storage projection and
revalidates every contributor's retained source evidence. Later postings do not replace the
population already selected. Missing support blocks the complete amount; a verified subset cannot
stand in for the whole balance. Derived table totals retain explicit unavailable evidence state.
Holdings requires a source-owned retained position/mark snapshot before an amount passport can be
enabled; no amount-proof identity is created from a name, symbol, or displayed value.

During migration, legacy `AmountCell` supports its existing statement conventions, but new
nullable values must use `FinancialValue`. Do not use zero-as-dash for nullable amounts.

Focused coverage: `exact-financial-value.test.ts`, `financial-value.test.tsx`,
`TrialBalanceTable.test.tsx`, and `FinancialValueReadContractTests`.

## Server-side numeric contracts

These boundaries keep a mathematically valid operation from producing a financially meaningless
number. Each has focused coverage named beside it.

- **Price quotation on positions.** `IPosition.AverageCostBasis` is money per unit of quantity. A
  face-value bond's quantity is face and its market quotes are a percentage of par, so the
  position carries `IPosition.MarkQuotation` (`PositionPriceQuotation.PercentOfPar`). Convert a
  live quote with `PositionPriceQuotations.ToUnitPrice` before comparing it with cost or
  multiplying it by quantity, and convert back with `ToQuote` for anything read as a market price
  (the risk snapshot's `SymbolExposure.ReferencePrice`, which `OrderNotionalResolver` scales
  itself). Do not divide or multiply by 100 inline. Consumers: the risk exposure snapshot,
  workstation position rows and filled exposure. Coverage: `AggregatePortfolioExposureProviderTests`,
  `WorkstationPositionValuationTests`, `FixedIncomeFillBookingTests`.
- **Unavailable is not zero.** A comparison that lacks one side is `null` and exports as an empty
  cell. Shadow-NAV variance without a retained reported NAV is unavailable, and a consolidation
  that includes such a cut is unavailable too. Coverage: `ReportPackWorkflowServiceTests`,
  `reporting-screen.test.tsx`.
- **Unrepresentable results are per figure.** A solved yield whose effective annual rate does not
  fit in `decimal` is reported as `YieldUnrepresentable` for that yield
  (`BondWorkflowPricing.TryEffectiveAnnualYield`); it does not refuse the rest of the bond
  workflow. Coverage: `BondWorkflowPricingTests`.
- **Command amounts are exact at the stored scale.** Direct-lending projections are
  `numeric(24,2)` and PostgreSQL rounds on insert, while the aggregate JSON keeps every digit.
  Commands refuse an amount with more decimals than the loan currency's minor units allow, capped
  at two (`DirectLendingAmountPrecision`); they never round it. JPY loans take whole yen.
  Coverage: `DirectLendingAmountPrecisionTests` and the PostgreSQL integration test
  `Amounts_WithMorePrecisionThanTheProjectionColumns_AreRefusedSoBothReadPathsAgree`.
