# Financial Arrangement Builder

**Status:** hypothetical calculation and account funding analysis
**Owner:** Security Master / Direct Lending (shared contractual cash-flow engine)
**Reviewed:** 2026-12-10

The builder lets an analyst describe a supported financial arrangement — a fixed-rate bullet bond or
loan, an amortizing loan, an interest-only-then-amortizing loan, or a floating-rate loan — from a
small set of explicit economic components, and calculate it with the same
[`ContractualCashFlowEngine`](contractual-cash-flow-projection.md) that projects Security Master and
direct-lending terms. It adds templates, explicit rate units, component-combination rules, fee
obligations, a capability statement, comparison and amendment previews. It does not add a second
calculation engine or contract language. The account funding workflow can retain the exact input and result as analytical evidence.

A *financial arrangement* here is a structured economic description. It is not a legal agreement,
not a Security Master record, not a loan, and never a source of trading, settlement, cash or posting
authority.

## Concepts

| Concept | Representation |
| --- | --- |
| Template | `FinancialArrangementTemplates`: a bounded list of accepted rate kinds, repayments, fees and call rights, with stated limitations. |
| Contract definition | `FinancialArrangementDefinition` (schema version 1): portable, hashable JSON. |
| Economic components | Principal, fixed or floating interest (reference + spread, all-in floor/cap, observed fixings), repayment, fees, issuer calls, dated rate revisions. |
| Calculation contract | The definition maps to one `ContractualCashFlowContract` stream (`main`). |
| Contract revision | `ArrangementRateRevision` (effective date, rate, reason) → engine rate steps. |
| Projected cash flow | `ArrangementCashFlowLine` per component, signed for the perspective. |
| Capability assessment | `ArrangementCapability` rows: what is supported, partial, or unsupported. |

## Supported combinations

| Template | Interest | Repayment | Fees | Calls |
| --- | --- | --- | --- | --- |
| `fixed-rate-bullet` | Fixed, optional dated revisions | Bullet | Upfront, periodic fixed, exit | Bermudan issuer call from a first call date (retained, never assumed) |
| `fixed-rate-amortizing-loan` | Fixed, optional dated revisions | Equal principal, level payment, explicit schedule (residual is a disclosed balloon) | Upfront, periodic fixed, exit | — |
| `interest-only-then-amortizing-loan` | Fixed, optional dated revisions | N interest-only periods, then equal principal on the engine's payment dates | Upfront, periodic fixed, exit | — |
| `floating-rate-loan` | Reference + spread, all-in floor/cap, observed fixings with provenance, pinned forward curves | Bullet, equal principal, explicit schedule | Upfront, periodic fixed, exit | — |

Everything else is refused with a typed diagnostic (`Error` or `Unsupported`) rather than
approximated: commitment fees (no drawdown model), a floor or cap on the reference rate alone, calls
outside the bullet template, rate revisions on a floating arrangement, explicit repayments above the
principal, and unknown templates.

## Methodology

- **Rate units.** Every rate, spread, floor, cap, fixing and percentage fee is stated in the
  definition's `rateUnit` (`Fraction`, `Percent` or `BasisPoints`). Without it the definition is
  invalid; a normalized magnitude above 100% is rejected as a probable unit mistake.
- **Interest, principal, schedules, calendars, day counts, PIK, fixings and curves** are the engine's
  (see the [projection page](contractual-cash-flow-projection.md) and [contractual schedule](contractual-schedule.md)).
  Accrual and payment adjustment are declared separately in `conventions`; a declared calendar that
  cannot be resolved blocks the calculation.
- **Floors and caps** bound the all-in rate (reference plus spread), matching the engine.
- **Missing fixings.** A reset on or before the as-of date needs an observed fixing; a later reset
  needs a pinned forward curve known at the as-of date and knowledge cutoff. Otherwise the
  calculation is blocked and no cash is shown; zero is never substituted. A "fixing" dated after the
  as-of date is flagged and not used.
- **Fees** are computed outside the engine as separate lines: upfront on the start date, periodic on
  each engine payment date, exit on the final payment date; percentage fees apply to original
  principal. Fees never change the principal balance. No accounting recognition is implied.
- **Totals** use a payment convention for each perspective. Lender receipts and borrower outflows increase payments. A reverse interest payment reduces net interest, total payments and discounted cash. Weighted-average life is principal-weighted
  Act/365F years from the as-of date.
- **Comparison** (same currency and perspective only; no FX conversion) reports component totals and
  deltas against the first alternative, an optional present value at one user-supplied
  annual-compounded rate (Act/365F), and an effective annual cost that equates start-date net
  proceeds (principal less start-date fees) with later net payments. The effective cost requires a
  full schedule from origination, a positive advance after fees, at least one later positive net
  payment, and no later net receipt. No result is returned outside the search range of −99% to
  1000% annual effective. This is an analytical discounting measure.
- **Amendments** are previews. A rate change becomes a dated rate revision; a maturity change is
  limited to bullet repayment. The original definition is returned unchanged; any change to cash
  dated before the effective date is refused as a history rewrite. `accountingImpact` is always
  `NotDetermined`.

## Evidence and reproducibility

Each preview carries the definition hash, the engine result with its input/output hashes,
calendar snapshots and curve versions, with `sourceVersion = financial-arrangement-builder-v1` and
`hasContractOverride = true`. The definition round-trips through `FinancialArrangementJsonContext`
and reproduces identical lines and output hash. The builder preview itself is transient. Download a
calculated browser definition to keep the entered terms, including decimal strings.

## API

All routes require View Security Master or View Direct Lending and change nothing.

- `GET /api/financial-arrangements/templates`
- `POST /api/financial-arrangements/preview` — `{ "definition": {...}, "asOfDate", "knowledgeCutoff", "rateScenario", "curvePins" }`
- `POST /api/financial-arrangements/compare` — `{ "alternatives": [...], "discountRate", "discountRateUnit", ... }`
- `POST /api/financial-arrangements/amendments/preview` — `{ "original": {...}, "amendment": { "effectiveDate", "reason", "newRate", "newMaturityDate" } }`

The `contract` member of a preview is a `ContractualCashFlowContract` and can be supplied as the
explicitly hypothetical `contractOverride` of the Security Master or direct-lending projection
preview.

## Account asset-liability analysis

In the browser, preview a fixed-rate arrangement using the **Borrower** perspective, then select
**Download arrangement definition**. Open **Asset-liability analysis** for the target account,
select **Hypothetical borrower arrangement**, and paste the downloaded JSON. Enter a horizon, a
sourced opening-liquidity amount, and the discount basis for any economic-value calculation.

The existing account-analysis POST accepts an `arrangementDefinition` in place of `liabilities`.
Exactly one is required. Undeclared JSON members in the arrangement definition are rejected. The
service projects a single-currency, fixed-rate borrower definition through the
shared engine. The supported dates are unadjusted, with zero payment lag and no payment calendar.
The analysis date must fall on or after origination. Calls, floating interest, borrower receipts
and unsupported builder combinations are refused. Earlier payments are assumed to have followed
the hypothetical schedule. Outbound principal, interest and fees on or after the analysis date
enter the native-currency liability profile as **Projected**.

The funding ladder includes payments within its horizon. Economic liability value includes later
payments when the explicit discount basis covers them. A day-one fee is due in the first bucket,
at a discount factor of one. Loan proceeds are outside the analysis. Supply opening cash before
any fee the scenario still deducts. Rate shocks change discount factors for this fixed-rate debt,
with contractual payment amounts held constant.

The account-scoped retention envelope binds the exact submitted definition, derived component
profile, engine evidence, cutoffs and reported results. The complete snapshot remains available
through the existing retained-run GET. Matching retries reopen the same analysis. Changed terms
require a fresh run ID, so past results remain inspectable. This retention authorizes analytical
reproduction only. It creates no loan servicing record or arrangement revision history.

For a USD 100,000 two-year bullet at 6% with annual 30/360 accrual and a 1% upfront fee, the
projected payments are USD 1,000 at inception, USD 6,000 in year one and USD 106,000 at maturity.
An explicitly selected zero-rate discount yields a USD 113,000 economic liability value.

## Not supported

Fair value, option value or exercise optimization, risk and exposure, treasury cash-ladder
inclusion, accounting accrual or fee amortization, drawdowns and revolving balances, commitment
fees, multi-currency or multi-leg arrangements, persistence of drafts, document ingestion, and any
transaction authority.

## Validation

`FinancialArrangementBuilderTests` (`Meridian.Contracts.UnitTests`) carries hand-worked fixtures:
bullet, amortizing, floating with fixing, missing fixing, all-in floor and cap, interest-only,
fees, call retention, invalid and balloon principal schedules, rate and maturity amendments,
unsupported combinations, currency refusal, round-trip replay, hypothetical isolation, business-day
adjustment and comparison present value / effective cost. `FinancialArrangementEndpointTests`
(`Meridian.Tests`) covers the HTTP routes, permissions, and curve-pin cutoff resolution.
