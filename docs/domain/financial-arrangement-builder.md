# Financial Arrangement Builder

**Status:** calculation capability; hypothetical only, no persistence or posting
**Owner:** Security Master / Direct Lending (shared contractual cash-flow engine)
**Reviewed:** 2026-12-11

The builder lets an analyst describe a supported financial arrangement — a fixed-rate bullet bond or
loan, an amortizing loan, an interest-only-then-amortizing loan, or a floating-rate loan — from a
small set of explicit economic components, and calculate it with the same
[`ContractualCashFlowEngine`](contractual-cash-flow-projection.md) that projects Security Master and
direct-lending terms. It adds templates, explicit rate units, component-combination rules, fee
obligations, a capability statement, comparison and amendment previews. It does not add a second
calculation engine, a contract language, or any store.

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
| `fixed-rate-amortizing-loan` | Fixed, optional dated revisions | Equal principal, level payment, explicit schedule (residual is a disclosed balloon) | Upfront, periodic fixed, exit, annual on opening balance | — |
| `interest-only-then-amortizing-loan` | Fixed, optional dated revisions | N interest-only periods, then equal principal on the engine's payment dates | Upfront, periodic fixed, exit, annual on opening balance | — |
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
  each engine payment date, exit on the final payment date; the existing percentage-of-original-principal basis uses the amount at origination. Fees never change the principal balance. No accounting recognition is implied.
- **Totals** are unsigned for the perspective. Weighted-average life is principal-weighted
  Act/365F years from the as-of date.
- **Comparison** (same currency and perspective only; no FX conversion) reports component totals and
  deltas against the first alternative, an optional present value at one user-supplied
  annual-compounded rate (Act/365F), and an effective annual cost that equates start-date net
  proceeds (principal less start-date fees) with later payments. This is analytical, not fair value.
- **Amendments** are previews. A rate change becomes a dated rate revision; a maturity change is
  limited to bullet repayment. The original definition is returned unchanged; any change to cash
  dated before the effective date is refused as a history rewrite. `accountingImpact` is always
  `NotDetermined`.

## Annual fee on opening loan principal

For the two fixed-rate amortizing templates, elect `AnnualOpeningBalance` with the basis
`AnnualRateOnLoanAccrualPeriods`. The amount is an annual rate in the definition’s explicit
rate unit. This election uses the loan’s accrual boundaries, day count and payment schedule.
The borrower pays the lender in the loan currency. The fee is due even for a zero-coupon period.
Negative fixed coupons and negative coupon revisions are outside this combination. A comparison
including this fee refuses a competing offer with interest cash flows in the opposite direction.

For each period, multiply the balance at the start of accrual by the annual rate fraction and
the contractual year fraction. Round the result once to eight decimal places, midpoint away
from zero. A repayment effective at the opening boundary is reflected in that period’s balance.
A repayment later in the period affects subsequent opening balances. Moving the payment date
alone leaves that period’s accrual fraction intact. A later as-of date filters obligations by
payment date after the engine has reconstructed the balances from origination.

For example, a USD 100,000 five-year loan repays USD 20,000 annually. With five exact one-year
periods, a 6% coupon and a 1% annual fee, the first period incurs USD 6,000 interest and a
USD 1,000 fee. The fifth incurs USD 1,200 interest and a USD 200 fee. Across the loan, the
borrower pays USD 100,000 principal, USD 18,000 interest and USD 3,000 fees. An alternative
with a single 1% upfront fee costs USD 2,000 less in undiscounted payments. The comparison
uses the respective payment dates when discounting each alternative.

In the browser, open **Portfolio → Loan book → Model a hypothetical loan or bond**, choose a supported
amortizing template, enter the coupon and repayment terms, then elect the annual fee. Its rate uses
the same unit selector as the coupon. The browser supports equal principal, level payment and the
interest-only lead-in. Callers can also submit explicit principal installments through the API.

For the five-year example, submit the following body to `POST /api/financial-arrangements/preview`.
The comparison endpoint accepts the same definition in its `alternatives` array.

```json
{
  "definition": {
    "schemaVersion": 1,
    "templateId": "fixed-rate-amortizing-loan",
    "name": "Synthetic five-year borrower",
    "currency": "USD",
    "principal": 100000,
    "startDate": "2026-01-01",
    "maturityDate": "2031-01-01",
    "paymentMonths": 12,
    "dayCount": "Thirty360",
    "rateUnit": "Percent",
    "fixedRate": 6,
    "perspective": "Borrower",
    "repayment": { "kind": "EqualPrincipal" },
    "fees": [{
      "feeId": "servicing",
      "kind": "AnnualOpeningBalance",
      "basis": "AnnualRateOnLoanAccrualPeriods",
      "amount": 1
    }]
  }
}
```

Each nonzero fee line identifies the fee and accrual period, including when two explicit
contractual periods pay on the same date. Formula repayment schedules with colliding installments
and periods paying before accrual ends are outside this methodology. A required calendar must
cover the relevant dates.

## Evidence and reproducibility

Each preview carries the definition hash, the engine result with its input/output hashes,
calendar snapshots and curve versions, with a builder methodology identifier and
`hasContractOverride = true`. The definition round-trips through `FinancialArrangementJsonContext`
and reproduces identical lines and output hash. Nothing is retained server-side; the caller keeps
the definition.

A definition electing the opening-balance charge uses source version
`financial-arrangement-opening-balance-fee-v1`. The engine output hash covers the underlying
loan projection. Reproduce fee obligations using the definition, fee methodology, request and
applicable calendar evidence, and compare the returned arrangement lines. The existing schema
version remains 1. Older clients must recognize the new fee kind and basis to calculate it.
Every fee row must supply an explicit JSON `amount`, including a contractual zero.

## API

All routes require View Security Master or View Direct Lending and change nothing.

- `GET /api/financial-arrangements/templates`
- `POST /api/financial-arrangements/preview` — `{ "definition": {...}, "asOfDate", "knowledgeCutoff", "rateScenario", "curvePins" }`
- `POST /api/financial-arrangements/compare` — `{ "alternatives": [...], "discountRate", "discountRateUnit", ... }`
- `POST /api/financial-arrangements/amendments/preview` — `{ "original": {...}, "amendment": { "effectiveDate", "reason", "newRate", "newMaturityDate" } }`

The base engine contract carries principal and coupon economics. Arrangement-level fees are
calculated in the workbench. For a fee-bearing definition, retain the complete arrangement
definition and preview for replay. The Security Master and direct-lending override paths cannot
reproduce those fee obligations from a base engine contract.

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

A Chromium walkthrough submitted a two-year USD 100,000 borrower example through an isolated
adapter to the C# builder. At 6% interest with equal principal repayments and a 1% annual fee,
the workbench showed USD 9,000 interest, USD 1,500 fees and USD 110,500 total payments.
[Browser calculation evidence](../status/evidence/arrangement-opening-balance-fee.png)

The [baseline capability matrix and scenario review](../status/financial-arrangement-economics-assessment.md)
and [ranked opportunities](../status/financial-arrangement-opportunities.md) record the evidence behind this increment.
