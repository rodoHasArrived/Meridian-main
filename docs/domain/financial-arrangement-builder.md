# Financial Arrangement Builder

**Status:** hypothetical calculations, value and risk estimates, an account forecast overlay, an amortized-cost preview, call, put and prepayment scenarios, a floating-rate shift grid, fixing requirements, account funding analysis and portable evidence (optionally with retained call and prepayment scenarios). No posting authority.
**Owner:** Security Master / Direct Lending (shared contractual cash-flow engine)
**Reviewed:** 2026-12-28

The builder lets an analyst describe a supported financial arrangement — a fixed-rate bullet bond or
loan, an amortizing loan, an interest-only-then-amortizing loan, a floating-rate loan, or a fixed- or floating-rate delayed-draw loan — from a
small set of explicit economic components, and calculate it with the same
[`ContractualCashFlowEngine`](contractual-cash-flow-projection.md) that projects Security Master and
direct-lending terms. It adds templates, explicit rate units, component-combination rules, fee
obligations, a capability statement, comparison and amendment previews. It does not add a second
calculation engine or contract language. The account funding workflow can retain the exact input and result as analytical evidence.

A *financial arrangement* here is a structured economic description. It is not a legal agreement,
not a Security Master record, not a loan, and never a source of trading, settlement, cash or posting
authority.

## Design repayments from forecast cash

On the browser Loan Book, select **Model a hypothetical loan or bond**, then **Design repayments
from forecast cash**. On the WPF Direct Lending page, expand **Design a repayment schedule from
a cash forecast**. The design is independent of any selected loan. Both editors send the same
exact decimal text in `RepaymentDesignRequest`. The shared `RepaymentDesign` adapter verifies evidence and calls `FinancialArrangementSculpting`. Use a decimal point, no grouping and
YYYY-MM-DD dates.

1. Identify the project, forecast source (for example a budget register), revision and as-of date.
   The date must be on or before the modeled loan start. These are analyst declarations. Do not
   include credentials or private account identifiers.
2. Enter the currency, principal, fixed annual rate in percent, fee per payment and minimum
   coverage multiple. Use the [fixed 30/360 profile](../examples/debt-service/README.md) with
   first-of-month boundaries, 2–60 regular unadjusted periods and no cash carry.
3. Add one ordered row per payment date. State cash available before debt service and a downside
   amount no higher than that cash. Calculate to see the proposed installments, total cost and
   interest difference against equal principal. A negative downside headroom means cash misses
   the coverage target. A positive shortfall means cash cannot cover the payment itself. A dash
   means no ratio because service is zero. These diagnostics do not determine default.
4. Save the repayment packet to retain the forecast and results. Reopen it from either client.
   The service checks the fingerprint and recomputes the full design before returning editable
   terms. Edits invalidate results. Save a revised scenario under a new filename to keep the
   original. Exporting only the loan definition produces a schema 1 explicit schedule for the
   ordinary arrangement builder and omits forecast provenance.

Try the [synthetic solar project packet](../examples/debt-service/repayment-packet.json) to verify
the two annual payments of USD 26,100 and USD 84,900.

`POST /api/financial-arrangements/repayment-design` requires ViewSecurityMaster or ViewDirectLending.
Send exactly one of `draft` (see [the shared fixture](../../tests/fixtures/repayment-design.json))
or `packet` (the UTF-8 JSON file as an opaque string, at most 128 KiB). Economic refusals return
errors without a proposal. Invalid JSON shapes return HTTP 400. Unknown fields, duplicate keys and
numeric tokens in text fields are refused. A packet is distinct from a CLI study or a generic
arrangement evidence export.

Packet version 1 binds the full draft, including both cash paths, to the sizing profile, builder,
engine, schedule kernel, definition hash, payment breakdown and comparison totals. A changed or
unsupported study must be investigated using its original version. The digest checks consistency
and cannot authenticate a forecast, establish a recording time or prove approval. Files remain
under the user's control. No server retention, registration, servicing, credit decision or
posting follows. Existing CLI inputs and stored agreement formats are unchanged.

## Concepts

| Concept | Representation |
| --- | --- |
| Template | `FinancialArrangementTemplates`: a bounded list of accepted rate kinds, repayments, fees and call rights, with stated limitations. |
| Contract definition | `FinancialArrangementDefinition` (schema version 1): portable, hashable JSON. |
| Economic components | Principal, fixed or floating interest (reference + spread with optional dated spread steps, a floor/cap on the all-in or the reference rate, observed fixings), repayment, fees, issuer calls, dated rate revisions, a commitment with dated draws and reductions. |
| Calculation contract | The definition maps to one `ContractualCashFlowContract` stream (`main`). |
| Contract revision | `ArrangementAmendment` (effective date, reason, changed terms) → a dated rate revision, spread step, fee step, floor and cap step or commitment reduction, or a new maturity. |
| Recorded revision history | `FinancialArrangementRevisions.Reconstruct`: recorded amendments applied in order, each with a recording date and an effective date; terms as known on any recording date and the revision that set each cash line. |
| Projected cash flow | `ArrangementCashFlowLine` per component, signed for the perspective. |
| Capability assessment | `ArrangementCapability` rows: what is supported, partial, or unsupported. |
| Contingent scenario | `FinancialArrangementScenarios.CallScenarios`: the to-maturity case beside one hypothetical whole call per eligible date. |
| Prepayment right and scenario | `ArrangementPrepaymentTerms` (optional early-repayment fee on prepaid principal); `FinancialArrangementPrepayments.Scenario`: the contractual schedule beside stated hypothetical prepayments. |
| Observation requirement | `FinancialArrangementScenarios.FixingRequirements`: each reference-rate reset the engine needs and its status at the as-of date. |
| Portable calculation evidence | `FinancialArrangementEvidencePacket`: exact request, complete preview including fees, retained calendar/curve inputs, supported method versions and content digest. |

## Supported combinations

| Template | Interest | Repayment | Fees | Calls and puts | Prepayment right |
| --- | --- | --- | --- | --- | --- |
| `fixed-rate-bullet` | Fixed, optional dated revisions | Bullet | Upfront, periodic fixed, exit | Bermudan issuer call and Bermudan holder put, each from a first date (retained, never assumed) | Optional; preserve only |
| `fixed-rate-amortizing-loan` | Fixed, optional dated revisions | Equal principal, level payment, explicit schedule (residual is a disclosed balloon) | Upfront, periodic fixed, exit, annual on opening balance | — | Optional; preserve, or recast for equal principal and level payment |
| `interest-only-then-amortizing-loan` | Fixed, optional dated revisions | N interest-only periods, then equal principal on the engine's payment dates | Upfront, periodic fixed, exit, annual on opening balance | — | Optional; preserve only |
| `floating-rate-loan` | Reference + spread, dated spread steps on accrual starts, floor/cap on the all-in rate or the reference rate (one stated basis), observed fixings with provenance, pinned forward curves | Bullet, equal principal, explicit schedule, or N interest-only periods then equal principal | Upfront, periodic fixed, exit | — | Optional; preserve, or recast for equal principal |
| `fixed-rate-delayed-draw-loan` | Fixed, optional dated revisions | Bullet, explicit schedule, or N interest-only periods then equal principal | Upfront, periodic fixed, exit, commitment, per draw, per cancellation | — | — |
| `floating-rate-delayed-draw-loan` | As `floating-rate-loan` | Bullet, explicit schedule, or N interest-only periods then equal principal | Upfront, periodic fixed, exit, commitment, per draw, per cancellation | — | — |

Everything else is refused with a typed diagnostic (`Error` or `Unsupported`) rather than
approximated: commitment fees and draws outside the delayed-draw templates, separate bounds on both the reference and the all-in rate, a spread step inside an accrual period, calls
and puts outside the bullet template, rate revisions on a floating arrangement, explicit repayments above the
principal, and unknown templates.

## Methodology

- **Rate units.** Every rate, spread, floor, cap, fixing and percentage fee is stated in the
  definition's `rateUnit` (`Fraction`, `Percent` or `BasisPoints`). Without it the definition is
  invalid; a normalized magnitude above 100% is rejected as a probable unit mistake.
- **Interest, principal, schedules, calendars, day counts, PIK, fixings and curves** are the engine's
  (see the [projection page](contractual-cash-flow-projection.md) and [contractual schedule](contractual-schedule.md)).
  Accrual and payment adjustment are declared separately in `conventions`; a declared calendar that
  cannot be resolved blocks the calculation.
- **Floors and caps** have one stated `floorCapBasis`. `AllInRate` bounds reference plus spread (engine
  `Floor`/`Cap`). `ReferenceRate` bounds the reference rate alone before the spread is added (engine
  `ReferenceFloor`/`ReferenceCap`), as a benchmark floor in a loan agreement does. The order is fixed:
  reference (observed fixing, or shifted forward-curve value), then reference bounds, then the spread in
  force, then all-in bounds. With a 2% fixing, 1% spread and a 4% floor, the reference basis gives 5% and
  the all-in basis gives 4%. A 0% reference floor turns a −0.5% fixing into 0%, so a 2% spread pays 2%.
- **Spread steps.** `floating.spreadSteps` lists dated contractual spreads (for example a margin
  step-up), each with a required `reason`. A step applies from its `effectiveDate` until the next step;
  before the first step the base `spread` applies. Each date must be an accrual period start from the
  engine's own schedule (`SpreadStepNotOnAccrualStart` otherwise), so no period is split between two
  spreads without a stated split-accrual method. Steps are contractual terms. A spread
  amendment adds one more step, with the amendment's reason. Definitions and engine contracts that
  state no reference bound or step serialize exactly as before, so retained hashes do not move.
- **Missing fixings.** A reset on or before the as-of date needs an observed fixing; a later reset
  needs a pinned forward curve known at the as-of date and knowledge cutoff. Otherwise the
  calculation is blocked and no cash is shown; zero is never substituted. A "fixing" dated after the
  as-of date is flagged and not used.
- **Fees** are computed outside the engine as separate lines: upfront on the start date, periodic on
  each engine payment date, exit on the final payment date; the existing percentage-of-original-principal basis uses the amount at origination. Fees never change the principal balance. No accounting recognition is implied.
- **Totals** use a payment convention for each perspective. Lender receipts and borrower outflows increase payments. A reverse interest payment reduces net interest, total payments and discounted cash. Weighted-average life is principal-weighted
  Act/365F years from the as-of date.
- **Comparison** (same currency and perspective only; no FX conversion) reports component totals and
  deltas against the first alternative, an optional present value at one user-supplied
  annual-compounded rate (Act/365F), and an effective annual cost that equates start-date net
  proceeds (principal less start-date fees) with later net payments. The effective cost requires a
  full schedule from origination, a positive advance after fees, at least one later positive net
  payment, and no later net receipt. No result is returned outside the search range of −99% to
  1000% annual effective. This is an analytical discounting measure.
- **Amendments** are previews. A fixed-rate change becomes a dated rate revision, a floating spread
  change a dated spread step, a fee, floor or cap change a dated step, and a cancellation of undrawn
  commitment a dated reduction. A maturity change to an amortizing arrangement must state how the
  remaining principal is repaid. The original definition is returned unchanged; any change to cash
  dated before the effective date is refused as a history rewrite. `accountingImpact` is always
  `NotDetermined`.

## Recorded revision history

An amendment preview compares one change with the original. A revision history keeps every change
that was recorded and when it became known. Each `ArrangementRecordedAmendment` has a
`revisionId`, a `recordedOn` date and the same `amendment` terms the preview accepts. Revision 0 is
the original, recorded on `originalRecordedOn`.

- **Application.** Amendments are applied in list order. Each is passed through the amendment preview
  against the revision before it, so the same rules apply, including no change to cash before the
  effective date. A history
  stops at the first refused amendment (`RevisionRefused`, with the preview's reason, or the reason the
  amended terms could not be calculated, attributed to `amendments[i]`) and shows no terms in force.
- **Recording order.** `recordedOn` must not decrease and must not precede the original
  (`RevisionsOutOfRecordingOrder`).
- **No restatement of cash already due.** An amendment that changes a line dated before its own
  recording date is refused (`AmendmentRestatesRecordedCash`). An effective date earlier than the
  recording date is accepted when no such line changes. An `EffectiveBeforeRecorded` warning states
  that interest accrual is restated from the effective date and that any accounting consequence is
  not determined.
- **Duplicates.** The same `revisionId` with identical content is applied once
  (`DuplicateRevisionIgnored`). The same identifier with different content, or the reserved
  identifier `original`, is refused (`RevisionIdConflict`).
- **Terms as recorded.** With `asRecordedOn`, the terms in force are the latest revision recorded on or
  before that date. Amendments recorded later remain listed but do not affect the view. A date before
  the original recording is refused (`NotRecordedYet`). Without it, the latest revision is in force.
- **Governing revision.** Each cash line of the terms in force names the latest revision, up to the
  one in force, that changed that component's amount on that date, matched by fee identifier. Otherwise it names the original.

Each revision is calculated with the installed calendars and the same pinned forward curves, from one
as-of date. That date is the start date unless `asOfDate` is given. Each revision keeps its full
definition, definition hash, totals and dated changes from the prior revision. The supplied
definitions are never modified.

For a USD 100,000 three-year 5% bullet (30/360, annual) recorded on 2025-12-15, a repricing to 6%
effective 2027-01-01 and recorded on 2026-11-30 gives coupons of 5,000, 6,000 and 6,000, a total of
117,000. As recorded on 2026-06-30 the original 115,000 applies throughout. A one-year extension
effective 2028-01-01 and recorded on 2027-12-01 moves the 100,000 to 2030 and adds a 6,000 coupon,
for a total of 123,000. The 2029 coupon remains set by `rev-1`. The same repricing recorded on
2028-02-01 is refused, because the 2028-01-01 coupon was already due.

### Amending a floating spread or a commitment

- **Spread (`newSpread`).** The new spread applies from the effective date, which must be an accrual
  period start (`SpreadStepNotOnAccrualStart` otherwise). If the contract already has a spread step on
  or after that date, the amendment is refused (`AmendmentPrecedesExistingSpreadStep`), because it does
  not say whether the later step still applies.
- **Cancellation (`cancelCommitment`).** The amount leaves the undrawn commitment on the effective date.
  Every rule for a stated [reduction](#delayed-draws-and-commitment-fees) applies: it cannot take
  commitment that a stated draw uses. Any per-cancellation fee falls due that day.
- **Fee (`newFee`).** `{ "feeId", "amount" }` replaces one existing fee's amount; its kind and basis stay,
  and 0 ends it. Periodic, opening-balance and commitment fees change from an accrual period start, so a
  payment covering the period before keeps the old amount. Exit and event fees use the amount in force
  on the day they are due. An upfront fee cannot change.
- **Floor and cap (`newBounds`).** `{ "floor", "cap" }` replaces both bounds from an accrual period start,
  on the basis the definition already states. A null bound is removed.
- **Maturity of an amortizing arrangement.** `newMaturityDate` needs `reamortization.election`:
  `PreserveInstallments` keeps the installments and leaves a balloon, `RecastInstallments` spreads the
  outstanding principal over the remaining payment dates, and `StateInstallments` lists them. A level
  payment is recast to one new level payment. The effective date must be a payment date. Principal through
  that date is kept exactly, and the rest becomes an explicit schedule. The same election lets a
  level-payment loan be repriced (`newRate`) without moving past payments. Keeping installments at a new
  rate is refused for a level payment, because it does not say what stays the same. The amended terms remember
  their formula, so a schedule can be recast again, unless its installments were stated.
- **As-of date.** A floating reset on or before `asOfDate` uses its fixing, and a later one uses the
  pinned curve. The as-of date cannot be later than the effective date (`AsOfAfterEffectiveDate`),
  because the amendment would then change cash that is not shown. Lines before the as-of date are not
  shown but are still checked: every amount for fixed terms, and the schedule dates for floating terms.
- **Curves.** Every revision uses the same pinned curves, so differences come from the terms. A curve
  published after the as-of date or knowledge cutoff is refused, and a missing rate is never zero.

USD 360,000 for 2026 at a 4% reference plus 2%, quarterly Actual/360, pays 5,400, 5,460, 5,520 and
5,520. A repricing to plus 1% effective 2026-07-01 lowers the last two payments to 4,600 each, so
interest falls from 21,900 to 20,060. The first two payments remain set by the original.

USD 100,000 repaying 20,000 a year for five years has 60,000 left after the second payment. Extended by two
years and recast, it repays 12,000 a year for five years. Shortened by one year with installments kept, it
repays 20,000 and then 40,000.

An amendment also may not change interest or principal due on its effective date, because both belong to the
period before it.

The history is a calculation over caller-supplied revisions. Nothing is stored, applied, posted or
settled. `accountingImpact` is always `NotDetermined`, and the response is never postable and grants
no transaction authority. In the browser, **Recorded revision history** appears below a calculated
preview.

## Hypothetical call scenarios

A call provision on the fixed-rate bullet template is retained and never assumed. `POST
/api/financial-arrangements/call-scenarios` returns the contractual projection to maturity beside one
scenario per eligible call date. Each scenario passes a hypothetical, whole-balance call selection to
the shared engine's existing exercise path, which prices the call and redeems the balance. Nothing is
recorded, noticed, approved or exercised.

- **Eligible dates** come from the engine's Bermudan eligibility: coupon payment dates from the first
  call date. Dates before the as-of date and the final payment date (which is maturity) are excluded.
  At most 120 scenarios are returned; callers can select `exerciseDates`.
- **Cash.** On the exercise date the coupon due is paid, the outstanding principal is redeemed
  (`rateBasis` `HypotheticalCallRedemption`), and the call price above par is a separate
  `RedemptionPremium` line. No later cash follows. A premium appears only in scenarios, and the totals
  carry it in `redemptionPremium` and `totalPayments`. A zero premium is omitted from JSON, so existing
  previews, comparisons and evidence packets serialize unchanged.
- **Measures.** Each scenario reports interest and total-payment deltas against maturity, an optional
  present value at one user-supplied annual-compounded rate (Act/365F) and, for a full-life view, the
  effective annual rate equating start-date net proceeds with later payments. The response names the
  scenario with the lowest effective rate. These are analytical comparisons, not option value, fair
  value, exercise probability or an optimal-exercise rule.
- **Fees.** Upfront fees stay on the start date. Periodic and exit fees have no stated treatment on
  early redemption, so scenarios for definitions carrying them are refused
  (`CallScenarioFeeTreatmentUndetermined`) rather than truncated or accelerated.

For a USD 100,000 three-year 6% annual 30/360 bullet callable from year one at 102, the base case pays
USD 118,000. Called at year one, the holder receives USD 6,000 interest, USD 100,000 principal and a USD
2,000 premium: USD 108,000, an 8% effective annual rate. Called at year two, the holder receives USD
114,000, about 6.966%. The base case's Act/365F rate is just below 6% because 2028 is a leap year, so it
is the lowest of the three.

In the browser, enter a first call date and call price on the fixed-rate bullet template, preview, then
choose **Project hypothetical calls**.

## Holder puts and put scenarios

The fixed-rate bullet template also accepts `puts`: holder (lender) rights to require redemption on
each coupon payment date from `firstPutDate` at `cleanPricePercentOfPar`. The term is optional and
omitted from JSON when absent, so definitions without puts keep their hashes. It maps onto the shared
engine's existing `Put` exercise side, so no new pricing path was added. A put is never assumed: the
ordinary preview still runs to maturity, the capability statement adds `PutOptionality: Partial`, and
the obligation ladder lists each put as an excluded contingency.

`POST /api/financial-arrangements/put-scenarios` returns the to-maturity case beside one hypothetical,
whole-balance put per eligible date, through the same side-generic scenario code as calls. Eligibility,
the 120-scenario bound, the `exerciseDates` filter, the present value, the effective annual rate and the
refusal of periodic and exit fees (`PutScenarioFeeTreatmentUndetermined`) match call scenarios. The
redeemed principal carries `rateBasis` `HypotheticalPutRedemption`. The put price's difference from par
is a separate `RedemptionPremium` line (`HypotheticalPutPremium`); it is negative for a put below par.
The response does not name a "best" put: nothing here models whether or when a holder would exercise.

For a USD 100,000 three-year 6% annual 30/360 bullet puttable from year one at par, the base case pays
USD 118,000. Put at year one, the holder receives USD 6,000 interest and USD 100,000 principal: USD
106,000, a 6% effective annual rate over the 365-day year. Put at year two the holder receives USD
112,000. At a 98% put price the year-one scenario carries a USD −2,000 redemption premium and totals
USD 104,000. A bond with both a call and a put projects each side separately.

## Floating-rate shift grid

`POST /api/financial-arrangements/rate-shifts` runs a floating arrangement through every parallel shift
the shared engine defines (−300, −200, −100, 0, +100, +200 and +300 basis points). The engine adds the
shift to the pinned forward-curve value at each reset on or after the as-of date, then adds the spread
in force on the reset date and applies the floor and cap on their stated basis (a reference-rate bound applies
to the shifted reference before the spread). Observed fixings never move, and shifted reference rates are not
truncated at zero; only the contractual floor bounds the rate. With a 0% reference floor on a 1% curve and a
1% spread, −300 projects a 1% rate (the floor adds the full 2% the shift took below zero) where an all-in
0% floor would project 0%. `Stress` is excluded because it needs an
explicit rate path.

When the definition states a floor or cap, each shift is also calculated by the engine with both bounds
removed. Each period then reports `interest`, `unboundedInterest`, `boundEffect` (their difference) and
`bound`: `Floor` when the floor raised interest, `Cap` when the cap lowered it, `None` otherwise. Floating
templates have rate-independent principal, so periods and balances align across shifts. A period that
does not align is refused with `RateShiftPeriodsMisaligned` rather than filled with zero. Without a
pinned curve covering future resets, the base case is refused (`ForwardCurveMissing`,
`BaseCaseNotCalculated`) and no shift is shown. Amounts are positive payments for either perspective.

For USD 360,000 quarterly Actual/360 from 2026-01-01 to 2026-07-01 at reference plus 1%, the first
reset is observed at 4%. That period's 90 days pay USD 4,500 under every shift. A 4% forward curve
projects the 91-day second period at 1,000 × 91 × rate: USD 1,820 to 7,280 from −300 to +300. With
an all-in floor of 4% and cap of 7%, that period pays USD 3,640 at −300, −200 and −100, and USD 6,370 at
+200 and +300. The floor adds USD 1,820 at −300 and USD 910 at −200. The cap removes USD 910 at +300. At
−100 the rate sits exactly on the floor, so no effect is reported.

The grid is a deterministic what-if over contractual terms. It is not a risk measure, volatility,
probability, option value or fair value, and it creates no hedge. In the browser, a floating
arrangement shows **Shift the projected reference rate**. Pin the forward curve with the reference
index name as the role; without a pin the grid is refused.

## Voluntary prepayment

A definition can state the borrower's right to prepay principal with an optional `prepayment` term:
`{ "feeRate": 2, "feeId": "prepayment-fee" }`. `feeRate` is an early-repayment fee on the prepaid
principal, in the definition's `rateUnit`; omitting it means no fee is charged. The term is omitted
from JSON when absent, so definitions authored before it keep their hashes, previews and evidence
packets byte for byte. A stated right maps to the engine stream's existing `PrepaymentAllowed` and
`PrepaymentPenaltyRate`; with no selected prepayment neither changes any cash, and the preview adds a
`VoluntaryPrepayment` capability at `Partial`.

`POST /api/financial-arrangements/prepayment-scenario` returns the contractual projection beside the
same arrangement under stated hypothetical prepayments. Each prepayment is passed to the shared
engine as a dated `Amount` prepayment assumption with an explicit recast policy, so interest,
principal, balances, the fee and annual opening-principal fees come from the same walk as the
ordinary preview. Nothing is prepaid, recorded, settled or posted (`isConfirmedPrepayment` is always
false).

- **Application election.** `application` is required: `PreserveInstallments` keeps later scheduled
  principal or level payments (equal principal, level payment and explicit rows are paid until the
  balance is exhausted, so the term can shorten; a bullet keeps its maturity and repays the remainder);
  `RecastInstallments` recalculates later installments over the remaining payment dates and is limited
  to equal-principal and level-payment repayment. The agreement's election is never assumed.
- **Dates.** A prepayment must fall on a scheduled payment date that closes its accrual period, on or
  after the as-of date and before the final payment. Interest for the period ending that day is
  therefore unchanged, and the next period accrues on the reduced balance. A date between payment
  dates is refused because it needs an accrued-interest settlement term the definition does not carry.
- **Amounts.** The prepayment follows that date's scheduled principal. An amount above the remaining
  balance is refused (`PrepaymentExceedsBalance`), never clipped; prepaying the whole balance is a
  payoff and no later cash follows.
- **Lines.** The prepaid principal is its own `Principal` line (`rateBasis`
  `HypotheticalVoluntaryPrepayment`) beside the scheduled repayment; the fee is a `Fee` line with
  `rateBasis` `PrepaymentFee:PercentOfPrepaidPrincipal`. An ordinary preview never produces either.
- **Measures.** Totals for both projections, per-date component deltas, interest, fee, total-payment
  and weighted-average-life deltas, final payment dates, an optional present value at one
  user-supplied rate and, for a full-life view, the effective annual rate.
- **Fees.** Periodic and exit fees have no stated treatment when principal is repaid early, so
  scenarios for definitions carrying them are refused (`PrepaymentFeeTreatmentUndetermined`).
  Upfront fees stay on the start date; annual opening-principal fees follow the reduced balance.
- **Not modeled.** Behavioural prepayment speeds (CPR/SMM/PSA), refinancing incentives, notice
  periods, prepayment between payment dates, make-whole fees, fair value and any accounting
  treatment of the fee.

Worked example (hand-checked in `FinancialArrangementPrepaymentTests`): USD 100,000 at 6% 30/360,
five annual 20,000 repayments, 2% fee. Prepaying 30,000 at year one with installments preserved
gives interest 6,000 + 3,000 + 1,800 + 600 = 11,400, fee 600 and total payments 112,000 against
118,000, with the last payment in year four. Recast instead gives four 12,500 installments, interest
13,500 and total payments 114,100, with maturity unchanged.

## Floating-rate fixing requirements

`POST /api/financial-arrangements/fixing-requirements` takes the preview request and lists every
reference-rate observation the engine needs. Periods come from the engine's own schedule
(`ContractualCashFlowEngine.AccrualPeriods`), with the same period identifiers as the calculation. A
period needs a rate from its accrual start and again from each supplied fixing dated inside it, which
mirrors the engine's reset selection.

| Status | Meaning |
| --- | --- |
| `Observed` | A supplied fixing with provenance dated on or before the as-of date. Shows the all-in rate (reference after any reference bound, plus the spread in force on the reset date, after any all-in bound) and which bound applied: `ReferenceFloor`, `ReferenceCap`, `AllInFloor` or `AllInCap`. |
| `MissingObservation` | The reset precedes the as-of date and no fixing exists. The preview is blocked (`HistoricalFixingMissing`). |
| `ForwardCurveAvailable` | The reset is on or after the as-of date and the resolved pinned curve covers it without extrapolation. |
| `ForwardCurveRequired` | No resolved curve covers the reset. The preview is blocked (`ForwardCurveMissing`). |

Periods paid before the as-of date are still listed (`paymentInView: false`) because the engine
reconstructs the schedule from origination. Fixings dated after the as-of date are returned as unused
and flagged. Curve pins are resolved under the preview's as-of, knowledge-cutoff and currency rules.
`complete` is true only when no requirement is missing; zero is never substituted. In the browser,
preview a floating-rate loan and choose **List required fixings**.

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
the same unit selector as the coupon. The browser supports equal principal, level payment, the
interest-only lead-in and an explicit principal schedule. For an explicit schedule, choose
**Explicit principal schedule**, then add one dated row per repayment. Amounts stay exact decimal
strings. The server refuses rows above the principal, outside the term or on duplicate dates; any
unscheduled principal is a disclosed balloon at maturity. A repayment between payment dates
reduces the balance from that day, splitting the accrual, and the interest accrued on the repaid
principal is paid on the next payment date. For example, 100,000 at 6% 30/360 repaying 30,000 on
2027-06-15 pays 100,000 × 6% × 164/360 + 70,000 × 6% × 196/360 = 5,020 interest on 2028-01-01.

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
and reproduces identical lines and output hash. The engine contract does not include arrangement fee
lines, so an engine-only run packet cannot establish the complete arrangement result.

`FinancialArrangementEvidence.Export` calculates no new financial methodology: it verifies the
complete preview against its request and retained dependencies, then writes a bounded package.
The versioned packet includes the request, definition, component lines, totals, diagnostics,
capabilities, assumptions and the engine's retained curves and calendars. All financial decimals
are invariant JSON strings. The content digest covers the entire arrangement, including fees and
the source calculation culture. Replay uses that retained culture in a synchronous calculation
scope and restores the caller's culture afterward. Existing engine identifiers and previously
retained security/loan runs are not reformatted.

Export admits the original request before ordinary DTO binding: required economic members must
be present, unknown clauses and duplicate names are refused, and the existing exact schedule-decimal
parser rejects values that CLR decimal would round. Explicit zero remains distinct from omission.
String amounts use ungrouped invariant decimal literals; grouping, trailing signs and surrounding
whitespace are refused. Exact JSON-number exponent notation remains supported.
These admission checks apply to the new export endpoint; they do not change older preview binding.

`FinancialArrangementEvidence.Replay` validates the package and reproduces it with the existing
builder using only retained dependencies. It never looks up a current curve or installed calendar.
Curves must match their immutable pins, content digests, currency, as-of and knowledge-cutoff rules.
The engine's existing replay calendar enforces the retained query window and preserves original
coverage warnings. Unsupported package/builder/engine/schedule versions, missing or duplicate
properties, unknown fields, invalid dependency metadata and altered output are refused. Packages
larger than 4 MiB are refused. Failure exposes diagnostics without an accepted packet or financial
preview. A matching result establishes internal consistency, not source authenticity, approval or
legal enforceability. Supplied fixing source text still lacks independent publication-time evidence.

The portable workflow refuses negative fixed/rate-revision terms or evaluated negative interest,
including negative floating outcomes. The baseline builder's absolute component totals do not
establish a signed negative-interest payment methodology. This export boundary preserves existing
preview behavior while leaving that financial-methodology correction to its owning work. Zero
interest remains supported.

Open **Portfolio → Loan book → Model a hypothetical loan or bond**, calculate supported terms and
choose **Download arrangement evidence**. Download recalculates the captured terms against the
currently installed dependencies before saving those exact inputs. **Open arrangement evidence**
replays a saved file and shows its amounts, component lines, diagnostics, calculation warnings,
assumptions, source culture, limitations and retained evidence.
The original file can be downloaded again unchanged. Imported advanced schedules, calls, calendar
conventions and revisions remain complete in the saved JSON; this increment inspects them without
converting them into the simpler editable form. Editing terms in the form requires a fresh preview
before export. No server draft is retained, and the user-held file is the persistence boundary.

The builder preview is transient. Download the calculated definition to retain the entered terms and exact decimal strings.

### Reopening a saved definition

**Open a saved arrangement definition** reads a downloaded definition back into the form. The form
accepts it only if rebuilding the definition from the form gives exactly the same terms, so reopening
cannot drop or change one. Numbers keep every digit. A file that states a term twice, an unknown
template, another schema version and an evidence file are refused.

The form has repeating rows for fixings, spread steps, dated fixed-rate changes, calls, puts and additional fees. Each fee row
offers only the timing and basis pairs its template calculates. A saved fee keeps its identifier and its place in the list.

**Edit a copy** applies the same exact-rebuild rule to terms already on the page: an arrangement in the comparison, or an evidence
file the server has reproduced. The original stays as it was. An evidence file's as-of date, forward curves and
saved scenarios are not copied.

Some valid definitions still hold terms the form has no field for, such as advanced roll policies, dated fee changes, a named prepayment
fee or a payment frequency the form does not list. The form is then left unchanged and those terms are
listed. **Preview as saved** calculates the file as written, and the result is labelled as not
being the terms in the form. If the server does not know a stated term, no result is shown and the term is named. The file stays
on the user's machine; no draft is stored on the server.

### Retained call and prepayment scenarios

An evidence package can also keep the hypothetical call scenarios and one prepayment scenario
calculated for the same arrangement. The export request gains an optional `scenarios` member:
`{ "calls": { "exerciseDates", "discountRate", "discountRateUnit" }, "prepayment": { "prepayments": [{ "date", "amount" }], "application", "discountRate", "discountRateUnit" } }`.
A selection carries no definition, as-of date, cutoff, rate scenario or curve pins of its own. It
always uses the packet's own values, so a retained scenario cannot describe different terms. The
prepayment `application` election is required and is never defaulted.

Export calculates each selected scenario once against the same installed calendars and resolved
curves as the preview. A scenario is retained only if it calculates completely with no error or
unsupported diagnostic. Its base case (the to-maturity call projection, or the contractual
prepayment projection) must also have the same engine output hash as the retained preview. Call
scenarios run without forward curves, so a curve-dependent floating preview cannot retain them.
Otherwise the whole export is refused; a partial or clipped scenario is never saved. A packet with
scenarios uses schema version 2 (`FinancialArrangementEvidence.ScenarioSchemaVersion`). A packet
without them is still version 1, with unchanged bytes and digest, because the `scenarios` member is
omitted when absent.

Replay recalculates every retained scenario from the packet's definition and retained calendar and
curve snapshots, under the packet's calculation culture. It compares the complete scenario JSON,
including cash lines, totals, deltas, applied prepayments, present values and diagnostics. A forged
result or selection is refused with `EvidenceScenarioMismatch`, even when the content digest was
recomputed to match. So is a schema version that disagrees with scenario presence, or a selection
without its result. Retained scenarios remain hypothetical: not a confirmed redemption or prepayment,
not option value or fair value, not postable and without transaction authority. Annual
opening-balance fee arrangements still cannot be exported; adding a scenario does not bypass that
refusal.

In the browser, after **Project hypothetical calls** or **Project hypothetical prepayment**
calculates, the evidence section offers **Include the calculated …** (checked by default). Changing
any scenario input withdraws the scenario from the download until it is recalculated. Opening a
package with retained scenarios shows them under **Saved hypothetical scenarios** only after the
server has reproduced them.

A definition electing the opening-balance charge uses source version
`financial-arrangement-opening-balance-fee-v1`. The engine output hash covers the underlying
loan projection. Reproduce fee obligations using the definition, fee methodology, request and
applicable calendar evidence, and compare the returned arrangement lines. The existing schema
version remains 1. Older clients must recognize the new fee kind and basis to calculate it.
Every fee row must supply an explicit JSON `amount`, including a contractual zero.

## Value and risk

`POST /api/financial-arrangements/valuation` discounts the contractual cash after a valuation date. The caller
states a pinned Discount curve, a credit spread in basis points and where the spread comes from. A zero spread
is still stated. The spread is continuously compounded over ACT/365 years, like the shifts used for bonds and
liabilities.

- **What the value covers.** Cash due on the valuation date is reported separately. The value includes accrued
  interest, and the clean value deducts it. Accrued interest is not separated when the balance or rate changes
  inside the running period.
- **What it leaves out.** Calls, puts, prepayment rights, the time value of floors and caps, and the borrower's
  choice over undrawn commitment are named in `excludedValue`. `isCompleteEstimate` is then false and the browser
  says **Partial value**.
- **Sensitivity.** DV01, spread DV01, duration and convexity come from full revaluations. A floating loan's
  forward curve moves with its discount curve, and observed fixings stay fixed. Key-rate DV01s are for fixed-rate
  arrangements only.
- **Several arrangements.** `POST /api/financial-arrangements/risk` values up to 25 and adds value and DV01 within
  each currency. Lending and borrowing exposure and maturities are shown separately and never netted.

The credit spread is the caller's assertion, so every value rests on an unobservable input. It is not a price or
an approved mark. A curve is never extrapolated.

A two-year USD 100,000 bond at 6%, with discount factors of 0.95 and 0.90, is worth
6,000 × 0.95 + 106,000 × 0.90 = 101,100. Its DV01 is (5,700 × 1 + 95,400 × 2) × 0.0001 = 19.65.

## Effect on an account cash forecast

`POST /api/ledger/books/{book}/accounts/{account}/cash-forecasts/{snapshot}/arrangement-overlay` lays up to 25
arrangements over one retained forecast. It returns the lowest cash balance, first breach and funding need before
and after. The caller needs access to that account, and to curves when pins are sent. The forecast is verified first and never changed or saved.

Both sides start from the cash observed when the forecast was recorded, so an earlier shortage cannot hide a new
one, and stop at the end of its period. An arrangement in
a currency the account does not forecast is named and left out; nothing is converted. In the browser, open the
forecast and choose **Try hypothetical arrangements**.

## Amortized cost preview

`POST /api/financial-arrangements/accounting-preview` prepares an amortized-cost schedule for a fixed-rate loan. The
caller names the accounting policy and elects each fee's treatment: `EffectiveInterest` (upfront and exit fees only)
or `AsIncurred`. A missing election is refused.

One yield, stated in the loan's own day count, discounts later payments to the initial carrying amount. A par loan
without deferred fees and with one coupon therefore yields that coupon and amortizes nothing. A stepped coupon
is levelled into one yield, which shows as a yield adjustment. For a lender, illustrative entries use the
chart's registered loan roles. The chart has no role for unamortized loan fees, so those lines are marked.

The preview posts nothing. `unresolved` lists what a posting would still need: policy approval, classification,
expected credit losses and month-end accruals. Floating loans, delayed draws, negative interest and payments off
the period end are refused. Whether a rate change is a modification is not determined.

A 1% upfront fee on that two-year bond gives an initial amount of 99,000 and a yield of 6.54964%. Year one earns
6,484.15, so 484.15 of the fee is amortized, and year two amortizes the remaining 515.85.

The carrying amount after each payment is the later payments discounted at the yield, rounded once to the currency's
minor unit. Rounding does not build up from period to period, so a long loan at a high rate is not refused for it.

## API

All routes require View Security Master or View Direct Lending and change nothing.

- `GET /api/financial-arrangements/templates`
- `POST /api/financial-arrangements/preview` — `{ "definition": {...}, "asOfDate", "knowledgeCutoff", "rateScenario", "curvePins" }`
- `POST /api/financial-arrangements/compare` — `{ "alternatives": [...], "discountRate", "discountRateUnit", ... }`
- `POST /api/financial-arrangements/compare/periods` — the same request as compare; returns the summary comparison, payments by date, deltas from the first alternative, cumulative deltas and a per-alternative reconciliation to the total deltas.
- `POST /api/financial-arrangements/obligation-ladder` — `{ "arrangements": [...], "asOfDate", "bucket": "Month" | "Quarter" | "Year", "knowledgeCutoff", "rateScenario", "curvePins" }`; one to 25 arrangements, `asOfDate` required.
- `POST /api/financial-arrangements/amendments/preview` — `{ "original": {...}, "amendment": { "effectiveDate", "reason", "newRate", "newMaturityDate", "newSpread", "cancelCommitment", "newFee", "newBounds", "reamortization" }, "knowledgeCutoff", "asOfDate", "curvePins" }`
- `POST /api/financial-arrangements/revisions/history` — `{ "original": {...}, "originalRecordedOn", "amendments": [{ "revisionId", "recordedOn", "amendment": {...} }], "asRecordedOn", "knowledgeCutoff", "asOfDate", "curvePins" }`; at most 50 amendments.
- `POST /api/financial-arrangements/study/export` — supply `history` and optional `funding`, or supply `ladder` and required `funding`. Use the same inputs as the history and coverage routes.
- `POST /api/financial-arrangements/study/replay` — send the original file as the string `packageJson`.
- `POST /api/financial-arrangements/value/export` — use the valuation request with explicit pins and spread.
- `POST /api/financial-arrangements/value/replay` — send the original valuation file as the string `packageJson`.
- `POST /api/financial-arrangements/interim` — supply `request` with the fixed-rate preview terms and `date` for measurement.
- `POST /api/financial-arrangements/evidence/export` — the same request as preview, plus an optional `scenarios` selection (see *Retained call and prepayment scenarios*); returns the complete package as JSON bytes after successful calculation and reproduction.
- `POST /api/financial-arrangements/call-scenarios` — `{ "definition": {...}, "asOfDate", "exerciseDates", "discountRate", "discountRateUnit" }`
- `POST /api/financial-arrangements/fixing-requirements` — the same request as preview.
- `POST /api/financial-arrangements/put-scenarios` — `{ "definition": {...}, "asOfDate", "knowledgeCutoff", "exerciseDates", "discountRate", "discountRateUnit" }`
- `POST /api/financial-arrangements/rate-shifts` — `{ "definition": {...}, "asOfDate", "knowledgeCutoff", "curvePins" }`; floating templates only.
- `POST /api/financial-arrangements/prepayment-scenario` — `{ "definition": {...}, "prepayments": [{ "date", "amount" }], "application": "PreserveInstallments" | "RecastInstallments", "asOfDate", "knowledgeCutoff", "discountRate", "discountRateUnit", "rateScenario", "curvePins" }`
- `POST /api/financial-arrangements/break-even` — `{ "baseline": {...}, "alternative": {...}, "term": "FixedRate" | "FloatingSpread" | "UpfrontFee", "discountRate", "discountRateUnit", "knowledgeCutoff", "rateScenario", "curvePins" }`; returns the solved value in the alternative's unit, the three discounted totals, the residual and a solved hypothetical definition.
- `POST /api/financial-arrangements/evidence/replay` — `{ "packageJson": "<original file text>" }`; returns `verified`, `packet`, `replay` and diagnostics. Monetary operands in this response are exact strings.

The base engine contract carries principal and coupon economics. Arrangement-level fees are
calculated in the workbench. For a fee-bearing definition, retain the complete arrangement
definition and preview for replay. The Security Master and direct-lending override paths cannot
reproduce those fee obligations from a base engine contract.
Annual opening-balance fees require the complete preview. The portable evidence format does not yet support that fee version.

## Period comparison and obligation ladder

The summary comparison reports total differences. **Explain by period** shows when each
difference arises. Each alternative's preview lines are summed by payment date on the
comparison's common perspective, where a payment by the borrower is positive. This basis matches
the summary totals. Capitalized interest is not cash and is excluded. Each delta is the
alternative minus the first (baseline) alternative. The cumulative delta is the running sum of
net deltas. For each alternative the result reports:

- the first date on which its cash differs from the baseline;
- the dates on which the running difference changes sign;
- the largest amount by which it is ahead of, and behind, the baseline, with dates.

The period deltas must add back exactly to the summary interest, principal, fee and
total-payment deltas, or the explanation is reported incomplete. If any alternative cannot be
calculated, no period rows are produced (`PeriodComparisonIncomplete`). A partial explanation could
misstate timing. Currency, perspective and discount-rate checks are the summary comparison's checks.

For a USD 100,000 two-year loan at 6% (30/360, annual), a bullet pays 6,000 and then 106,000. Equal
principal repayment pays 56,000 and then 53,000. The amortizing loan pays 50,000 more in 2027 and
53,000 less in 2028. Its running difference changes sign in 2028 and ends at the 3,000 interest saving.

**Build obligation ladder** places one to 25 arrangements on a dated ladder from an explicit
as-of date. The arrangements may be lender and borrower arrangements in different currencies.
Amounts are signed for the holder:

- Positive amounts are lender receipts and borrower proceeds.
- Negative amounts are lender advances and borrower payments.
- A start date on or after the as-of date adds the principal advance.

Each line is labelled by how it is known:

- **Contractual**: from terms or an observed fixing with provenance.
- **Projected (forward curve)**: interest on a reset after the as-of date, which needs a pinned
  forward curve. Each arrangement uses only the pinned curves in its own currency.

Lines are grouped by native currency, calendar bucket (month, quarter or year) and that label.
Currencies are never combined, so there is no reporting-currency total without a stated FX
methodology. An arrangement that cannot be calculated is excluded with its reasons. Zero is never
substituted for a missing fixing or curve, and the ladder is reported incomplete. Each included
arrangement's lines, excluding the advance, must add back to its previewed total payments.
Call rights are listed as excluded contingencies and never assumed exercised.

The ladder is modeled obligations only. It is not settled cash, available liquidity, fair value or
an instruction, and it reserves, posts or pays nothing. It complements the account-scoped
asset-liability analysis below, which places one borrower arrangement against accepted holdings.

## Borrower cash coverage

In Loan Book, open the arrangement builder, choose **Borrower**, preview each arrangement and use **Add to comparison**. Build the obligation ladder with an explicit as-of date. For coverage, every selected arrangement counts as a simultaneous liability, including repeated entries. To compare mutually exclusive offers, run separate plans.

On a complete borrower ladder, enter opening cash in each currency, even when zero. Add any later contributions and choose **Check coverage**. Read the first shortfall, peak gap date and extra opening cash needed in each currency. A positive ending balance can hide an earlier gap. The table separates interest, principal and fees. The curve and assumed-draw columns identify portions of those payments, with assumed draws taking precedence when both apply. Each missing-contribution estimate removes only that contribution and shows the increase over the original opening cash requirement.

For example, preview an annual 30/360 bullet from 2026-01-01 to 2028-01-01 for USD 100,000 at 6 percent with a 1 percent upfront fee. Enter USD 5,000 at inception and USD 110,000 on 2028-01-01.

| Date | Funds added | Fees | Interest | Principal | Cash after payments |
|---|---:|---:|---:|---:|---:|
| 2026-01-01 | 5,000 | 1,000 | 0 | 0 | 4,000 |
| 2027-01-01 | 0 | 0 | 6,000 | 0 | −2,000 |
| 2028-01-01 | 110,000 | 0 | 6,000 | 100,000 | 2,000 |

An extra USD 2,000 at inception covers the gap. If the final contribution fails, the need rises by USD 106,000 to USD 108,000. Contributions arrive before payments that day. Signed balances carry without interest or assumed cures. All amounts use model precision. The analysis excludes proceeds, receipts and noncash capitalization. Accreted principal counts when payable. Contingent rights remain unexercised. No FX, settlement, covenant, intraday liquidity, fair value or accounting conclusion follows.

### API and retention

POST `/api/financial-arrangements/coverage` with `ladder` containing the existing obligation ladder request and `funding` containing entries such as `{"currency":"USD","date":"2026-01-01","amount":"5000"}`. The server rebuilds the ladder. Requests require Security Master or Direct Lending view permission. Use API curve pins for projected floating rates. The browser ladder has no curve selector.

Use one entry per currency and date, up to 1,000 entries, from the inclusive as-of date through each currency's last gross payment. Use positive invariant decimal strings below 10^16 with at most eight fractional digits. Opening cash may be zero. Gross service per currency is bounded at 10^19 with at most eight fractional digits per line. Strict request admission rejects unknown and duplicate properties, missing required terms and inexact decimals. Invalid plans and incomplete sources yield no coverage rows. Correct the named funding entry or inspect the returned ladder diagnostics. No payment in a currency also blocks coverage.

Funding stays in the browser until you explicitly save a study. See the [assessment and hand calculations](../engineering/arrangement-borrower-coverage.md).

## Saving and replaying a study

The builder can retain a full recorded revision history, a history with funding, or simultaneous borrower arrangements with funding. The browser downloads a versioned JSON file. Sessions have no server-side draft store.

1. Preview an arrangement, enter recording and effective dates and reconstruct its revision history. Choose **Save revision history** to retain the original, every supplied amendment, the reconstruction cutoff, cash changes and terms in force. **The file includes later amendments even if you select an earlier recording date.** The cutoff chooses the revision for the calculation and provides no access control or redaction.
2. For a borrower history, enter cash assumptions below the reconstructed terms and check coverage. For simultaneous obligations, use the comparison ladder instead. Choose **Save funding study** to include the original terms, dated funding, currency paths and missed-contribution results. A history uses only the terms in force for the funding calculation. The server derives them from the submitted history.
3. Use **Replay a revision or funding study** to check the complete file independently of any open draft. The browser displays the reconstructed history or cash paths only after the server has reproduced the result. An original forecast remains hypothetical even when its payment dates have passed.

Example with three annual 30/360 periods from January 1, 2026 and USD 100,000 principal. A 5% bullet owes USD 115,000 in all. Record a change on November 30, 2026 to 6% effective January 1, 2027. With USD 115,000 available at inception, the November 29 recording view has no deficit. The November 30 view owes 5,000, 6,000 and 106,000, leaving a 2,000 shortfall at maturity. Both views retain the original terms.

The study schema starts at 1, independently of the existing preview evidence schemas. Saving recalculates with installed dependencies and verifies replay before sending any bytes. Replay uses saved curve versions and holiday answers, checks the content digest and compares the complete recalculation, including computed authority flags. A matching digest cannot authenticate the source or prove that a fixing was published at a particular time. Use the original complete file. Retain files securely since they can contain financial assumptions and revision reasons.

Each study must fit 4 MiB. Each declared calendar needs a retained date range that covers all uses of that ID, including superseded maturities. Split a study if no such window exists. Insufficient source coverage blocks funding analysis and evidence export. Floating studies require matching forward index, currency and version, with at most one pin per arrangement. The existing portable preview restrictions on negative interest and unsupported source versions apply. New files leave existing definitions and preview packets unchanged.

## Business days and interim interest

Enter installed payment calendar IDs separated by commas. Joint calendars require business days in all members. Use WEEKENDS only for a weekends-only agreement. The calendar source resolves IDs on preview and does not expose a list for selection. The form supports unadjusted, following, modified following, preceding and modified preceding. Choose separately whether accrual dates move. A positive lag of up to 3,660 business days runs from the accrual end without first applying a payment roll. Review the returned accrual and payment dates and the source coverage warning before relying on a schedule.

**Interim cash interest** uses the same day-count apportionment as valuation. For an annual 6% USD 100,000 30/360 coupon beginning January 1, July 1 shows USD 3,000 accrued and zero due. On the next unadjusted coupon date USD 6,000 is due and that coupon contributes no unpaid accrual. Amounts are signed for the selected perspective. Same-day fees and principal appear separately.

Use a date within the term, on or after the preview date. This calculation requires fixed cash interest, covered calendar dates, distinct payments on or after accrual ends and no rate or balance changes within an open period. It excludes PIK, delayed draws and floating resets. This contractual preview does not determine effective-interest accounting, fee amortization, financial statement recognition or a month-end journal.

## Saving a valuation

After **Value and measure risk**, choose **Recalculate and download valuation evidence**. Use one pinned Discount curve, a stated credit spread and its source, plus a matching forward curve if needed. **Open valuation evidence** replays the projection, discounts its cash and reproduces the reported risk and exclusions without accessing current curves or calendars. A partial estimate stays partial. This separate schema 1 file includes the valuation date, cutoff, spread basis, curve snapshots, projection evidence, method version and calculation results. The 4 MiB limit and preview evidence restrictions apply.

For a two-year 6% annual USD 100,000 lender bullet and zero spread, discount factors 0.95 and 0.90 give 6,000 × 0.95 + 106,000 × 0.90 = USD 101,100. The central one-basis-point sensitivity is about USD 19.65. Neither calculation establishes an observable market price.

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

## Payment-in-kind interest

`ArrangementCapitalizedInterestTerms` states the percent of every accrual period's interest that is
added to principal at the accrual end instead of being paid (`capitalizedSharePercent`, above 0 and
at most 100; the unit is in the name so the share is never read as a fraction). The builder maps it
onto the engine's existing `PikFraction`, so later interest accrues on the accreted balance and the
final bullet repays original principal plus everything capitalized. Each capitalization is its own
`CapitalizedInterest` line with basis `CapitalizedNotCash`; totals, present value, effective annual
cost and the obligation ladder already exclude it from cash, so it is counted once, inside repaid
principal. The term is omitted from JSON when absent, so earlier definitions keep their hashes and
evidence packets.

Supported on `fixed-rate-bullet` and on `floating-rate-loan` with bullet repayment. Refused rather
than approximated: amortizing repayment (how capitalized amounts amortize is a separate term), call
provisions and holder puts (a call or put price in percent of par does not say whether par is
original or accreted), a prepayment right (coverage of capitalized interest is unstated), a negative
fixed rate or revision, a floating PIK without a floor that keeps the all-in rate at or above zero
(an all-in floor of at least zero, or a reference-rate floor plus the lowest stated spread of at
least zero), and a resolved schedule whose final principal payment precedes a capitalization (for
example `Preceding` with unadjusted accruals, `CapitalizedInterestAfterFinalRepayment`). A borrower
PIK toggle is not represented. In the obligation ladder, principal repaid on or after a
curve-dependent capitalization, and later interest on the accreted balance, are labelled
`ProjectedFromCurve`. The `CapitalizedInterest` capability is stated only for PIK definitions and leaves PIK
income recognition, accretion accounting and impairment undetermined.

Worked example: USD 100,000 at 10% for three annual 30/360 periods with 50% PIK pays 5,000, 5,250
and 5,512.50 in cash, capitalizes the same amounts, and repays 115,762.50 at maturity: 131,525 of
cash in total. At 100% PIK nothing is paid until 133,100 (100,000 × 1.1³) at maturity.

## Delayed draws and commitment fees

The two delayed-draw templates model a non-revolving commitment advanced over time. `principal` is the
total commitment. The required `delayedDraw` term states the `commitmentTerminationDate` and the `draws`
(`date`, `amount`). A draw schedule is never assumed: a template without one is refused
(`DelayedDrawTermsRequired`), and so is a draw term on any other template. The term is omitted from JSON
when absent, so other definitions, engine contracts, output hashes and evidence packets do not change.

- **Draws are assumptions.** Drawing is the borrower's election. The preview shows each advance as a
  `Drawdown` line (`AssumedDraw`), signed against payments. Draws are reported in `drawdowns` and are
  never part of `totalPayments`.
- **Interest** accrues on each draw from its date. It is paid on the next payment date. A draw inside a
  floating period accrues at that period's rate. A period that ends before the first draw needs no
  fixing, and the fixing inventory leaves it out.
- **Commitment fee.** Kind `Commitment` with basis `AnnualRateOnUndrawnCommitment`. Each accrual period
  is split at the draw and termination dates. The fee is the annual rate times the undrawn amount times
  the year fraction, summed over the period and rounded once to eight decimals. It uses the loan's day
  count and payment dates. It accrues up to but excluding the termination date. A draw reduces the
  undrawn amount from its own date. The Lending facility preview is different: it reports one day's fee
  for an actual loan and treats its last availability date as inclusive.
- **Percentage fees** state `PercentOfCommitment`. `PercentOfOriginalPrincipal` is refused because it does
  not say whether undrawn amounts count.
- **Commitment reductions.** Optional `delayedDraw.reductions` (`date`, `amount`, `reason`) permanently cancel
  undrawn commitment. A reduction moves no cash and never changes the outstanding balance. It lowers the
  commitment fee base from its own date. A `PercentOfCommitment` fee stays on the original commitment. Each
  reduction falls after the start date and before the termination date, and draws plus reductions can never
  exceed the commitment (`CommitmentReductionsExceedUndrawn`). A draw and a reduction may share a date, because
  both lower the undrawn amount and their order does not matter. A cancellation fee applies only when stated.
- **Event fees.** Kind `PerDraw` charges each stated draw and `PerCancellation` each stated reduction. The amount is
  fixed per event (`FixedAmount`) or a percent of what was drawn or cancelled (`PercentOfEventAmount`), rounded to
  eight decimals. It is due on the event date as its own line, never netted from the advance. Commitment that
  expires undrawn is not a cancellation, so it is not charged. In the ladder these fees are
  `ProjectedFromAssumedDraws` while anything can still be drawn. On the worked example below, a 1% draw fee is
  4,000 and 3,000, and a 0.5% fee on cancelling 200,000 is 1,000.
- **Reconciliation.** `commitment` lists each accrual period: opening undrawn less drawn less cancelled less
  expired equals closing undrawn. Every unit of the commitment is drawn on a stated date, cancelled or
  expires. A schedule that does not reconcile is not shown.
- **Equal principal after the draw period.** `InterestOnlyThenEqualPrincipal` divides the total *drawn*, not the
  commitment, over the payment dates after the stated interest-only periods. Repayments are whole
  minor units of the loan's currency, and the final repayment absorbs the rounding. The first repayment must fall after the commitment terminates, because the amount to repay is not
  settled before then. An earlier date is refused (`AmortizationStartsBeforeCommitmentEnds`) with the smallest
  interest-only count that works. The count is always stated, never inferred from the termination date.
- **Repayment** can start while draws continue, but never exceeds what is drawn and outstanding
  (`PrincipalScheduleExceedsDrawn`). A draw and a repayment on one date are refused because their order
  is not stated. Repaid principal does not restore the commitment.
- **Day counts.** Under 30/360, splitting a period on the 31st can change its total by a day. The
  `SplitAccrualNotAdditive` warning states both fractions; interest and fees use the split ones.

Consumers treat draws as follows. **Comparison** excludes draws from totals and discounted value, and
warns (`AdvanceScheduleDiffers`) when alternatives advance different amounts or dates. **Effective annual
cost** counts every draw on its date. It is returned only when the borrower's cumulative net cash changes
sign exactly once, from received to paid, which guarantees one positive rate (Norstrøm's condition).
Fees paid before the first draw break that condition, so no rate is shown. **Break-even** requires
identical draws. The **obligation ladder** shows draws as advances. While any commitment can still be drawn, it
labels draws and the interest, principal and commitment fees that depend on them as
`ProjectedFromAssumedDraws`. It lists commitment that no stated draw uses as an excluded contingency. **Asset-liability analysis**
accepts a fixed-rate borrower loan once its stated draws are in the past, and refuses pending ones.
**Evidence** replays draws and fees under source version `financial-arrangement-delayed-draw-v1`.

Worked example: USD 1,000,000 committed for three years at 6%, annual 30/360, with a 1% commitment fee and a
1% upfront fee. 400,000 is drawn on 2026-01-01 and 300,000 on 2026-07-01; the commitment ends on 2027-07-01.

| Date | Interest | Commitment fee |
| --- | --- | --- |
| 2027-01-01 | 400,000 × 6% × ½ + 700,000 × 6% × ½ = 33,000 | 600,000 × 1% × ½ + 300,000 × 1% × ½ = 4,500 |
| 2028-01-01 | 42,000 | 300,000 × 1% × ½ = 1,500 |
| 2029-01-01 | 42,000 | — |

With the 10,000 upfront fee and 700,000 of principal, the borrower pays 833,000. The other 300,000 expires undrawn.

Term-out example: the same loan without the upfront fee, with one interest-only period and 200,000 cancelled on 2026-10-01.

| Date | Interest | Commitment fee | Principal |
| --- | --- | --- | --- |
| 2027-01-01 | 33,000 | 600,000 × 1% × ½ + 300,000 × 1% × ¼ + 100,000 × 1% × ¼ = 4,000 | — |
| 2028-01-01 | 42,000 | 100,000 × 1% × ½ = 500 | 350,000 |
| 2029-01-01 | 350,000 × 6% = 21,000 | — | 350,000 |

The borrower pays 800,500. Of the 1,000,000 commitment, 700,000 is drawn, 200,000 is cancelled and 100,000 expires.
Without the cancellation the fees are 6,000, so cancelling saves 1,500. Adding both versions to a comparison shows that difference.

In the **obligation ladder**, repayments stay `ProjectedFromAssumedDraws` while anything can still be drawn. They become
contractual once the commitment terminates, or once the rest of it has been cancelled.

Not modeled: revolving re-borrowing, draw conditions, notice and minimum amounts, fees withheld from an advance,
draw probability, and accounting for the unfunded commitment. Prepayment, calls, puts,
payment-in-kind interest, level-payment amortization and equal principal without an interest-only count are not combined with draws.

## Short first period

`conventions.firstRegularDate` ends an irregular first period, for example when a loan closes mid-quarter and then pays on
quarter ends. The [schedule kernel](contractual-schedule.md) builds the dates, and the first period accrues only its own days.
It counts as one of the stated interest-only periods. A floating loan needs a fixing for it like any other period. In the
browser, enter **First regular payment date**. The form then sends a complete `conventions` block, because evidence export refuses
an incomplete one. Leaving it blank omits the block, so other definitions keep their hashes.

USD 120,000 at 6% quarterly 30/360 from 2026-02-15, regular from 2026-04-01: the first period is 46 days and pays 120,000 × 6% × 46/360 = 920.

## Break-even terms

`FinancialArrangementBreakEvenSolver.Solve` answers “what would this alternative have to charge to
cost the same as the baseline?”. It varies one alternative term, the fixed rate, the floating
spread or an additional fixed-amount upfront fee (`break-even-upfront-fee`), until the alternative's
discounted payments equal the baseline's at one stated analytical discount rate. Discounting is the
comparison's own present value (annual compounding over Act/365F years from the common start date;
capitalized interest excluded), and every evaluation is a full builder preview, so fees, fixings,
curves and PIK are exactly what a preview of the solved definition shows.

Both arrangements must advance the same principal on the same start date in the same currency and
from the same perspective; the discount rate and its unit are required. A rate or spread is
searched between 0% and 100% by bisection and reported to sixteen decimal places of a fraction, in
the alternative's own rate unit; an upfront fee is the start-date gap rounded to the currency's minor
unit (whole yen, for example). The solved definition is recalculated and its residual is reported
against a bound of one minor unit per cash date; a residual above the bound is a blocking
`BreakEvenResidualAboveTolerance` error, so the result is not solved and its terms cannot
be added to the comparison. The request's `term` is required; an omitted term is refused with 400 rather than defaulting. The response writes decimals as exact strings so the
solved definition round-trips through the browser unchanged.
A dearer alternative has no nonnegative fee, unless it is dearer by less than half a minor unit; then
the solved fee is zero and the gap is shown as the residual. An alternative
dearer even at 0% or unable to reach the baseline at 100% (for example under a binding cap) has no break-even in range, and a fixed
alternative with dated rate revisions is refused because the rate to solve is ambiguous.

Worked examples, discounting at 6% over whole years: a 6% two-year bullet with a 1% upfront fee
discounts to 101,000, so a fee-free alternative breaks even at
6% + 1,000 / (100,000 × (1/1.06 + 1/1.06²)) = 6.5454369%; a 5.5% alternative needs an upfront fee of
100,000 × 0.5% × (1/1.06 + 1/1.06²) = 916.70 against a fee-free 6%, or 917 if the loan
is in yen. The result is analytical: it is not a price, an offer, a recommendation or
fair value, and the browser only adds the solved terms to the comparison when the analyst chooses to.

## Not supported

- **Valuation and risk:** option value, exercise probability or optimization, the time value of floors and caps, default
  probability and loss, key-rate sensitivity of floating loans, non-parallel or explicit-path stresses in the shift grid.
- **Treasury:** treating arrangement cash as expected or settled, saving an overlay with a forecast, reporting-currency conversion.
- **Accounting:** posting, policy approval, impairment, modification or extinguishment tests, month-end accruals, amortized
  cost for floating or delayed-draw loans, borrower entries.
- **Rights:** call and put scenarios with periodic or exit fees, partial calls or puts, puts on loan templates, notice periods,
  prepayment between payment dates or with periodic or exit fees, behavioural prepayment speeds.
- **Terms:** separate bounds on both the reference and the all-in rate, any change inside an accrual period, spread steps on
  fixed-rate templates, adding a new fee by amendment, PIK toggles, PIK with amortization, calls, puts or prepayment, revolving
  balances, multi-currency or multi-leg arrangements.
- **Tools:** break-even solves of more than one term, server storage of drafts, document ingestion, and any transaction authority.

## Validation

`FinancialArrangementTermAmendmentTests` (`Meridian.Contracts.UnitTests`) carries hand-worked fee, floor, cap and maturity
amendments, and replays evidence written with the earlier support statements. `ArrangementFinancialsTests` (`Meridian.Tests`)
carries the value, risk and amortized-cost examples, and `AccountCashForecastTests.ArrangementOverlay` the forecast overlay.
`financial-arrangement-financials-panel.test.tsx` and `accounting-screen.arrangement-overlay.test.tsx` cover the browser.
`FinancialArrangementFloatingAmendmentTests` (`Meridian.Contracts.UnitTests`) carries hand-worked spread repricings and
cancellations, once and as a recorded history, with their refusals. `FinancialArrangementEventFeeTests` carries those for
fees on draws and cancellations. `FinancialArrangementAmendmentEndpointTests` (`Meridian.Tests`) covers both routes and
curve-pin cutoffs, and `financial-arrangement-open-definition.test.tsx` covers reopening saved definitions.
`financial-arrangement-term-rows.test.tsx` covers the repeating rows and editing a copy.

`FinancialArrangementDelayedDrawTests` (`Meridian.Contracts.UnitTests`) carries the hand-worked delayed-draw
fixtures for both templates, their refusals and every consumer listed above.
`FinancialArrangementTermOutTests` carries those for equal principal after the draw period, reductions, interest-only
floating loans and the short first period.
`FinancialArrangementDelayedDrawEndpointTests` (`Meridian.Tests`) covers the routes and replay on a fresh host,
and `financial-arrangement-delayed-draw.test.tsx` covers browser authoring.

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
`FinancialArrangementRevisionTests` (`Meridian.Contracts.UnitTests`) covers hand-worked recorded
histories, including repricing, extension, terms as recorded, governing revisions, refused cash
restatement, backdated acceptance, duplicates, recording order, refused amendments and isolation.
The endpoint test covers the route, its flags and its permission.

`FinancialArrangementObligationTests` (`Meridian.Contracts.UnitTests`) adds hand-worked period
comparisons and obligation ladders. The comparisons cover bullet versus amortizing, an upfront fee,
the borrower basis and the refusal of currency mixing or partial explanations. The ladders cover
mixed directions and currencies, curve-projected versus observed-fixing interest, own-currency
curves, exclusion without a zero rate, past advances, unexercised calls and request bounds.
`FinancialArrangementEndpointTests` covers both routes over HTTP, and
`financial-arrangement-obligation-panel.test.tsx` covers the browser panel, including an accessibility check.
`FinancialArrangementReferenceBoundsAndSpreadStepTests` (`Meridian.Contracts.UnitTests`) adds hand-worked
reference-rate floors and caps against the all-in basis, a zero floor on a negative fixing, the engine
mapping, the fixing inventory's bound labels, a quarterly spread step-up (USD 1,500, 1,500, 1,625, 1,625),
the spread in force per observed reset, refused mid-period, unreasoned, duplicate and out-of-term steps,
unchanged serialized bytes without the new terms, engine refusals on fixed streams and inverted
reference collars, and the shift grid's reference-floor attribution.
`FinancialArrangementFloatingTermsEndpointTests` (`Meridian.Tests`) posts both terms in the browser's
string-decimal shape, and `financial-arrangement-builder.floating.test.ts` covers the browser mapping.
`FinancialArrangementScenarioTests` (`Meridian.Contracts.UnitTests`) adds hand-worked call scenarios
(base retention, year-one and year-two calls, borrower perspective, upfront fees, refused fees and
dates, later as-of, unchanged definition) and fixing inventories (missing past fixing, observed
provenance, pinned-curve completion agreeing with the engine, all-in floor and cap, unused future
fixings). `FinancialArrangementEndpointTests` covers both routes, refusals and permissions, and the
browser `financial-arrangement-contingency-panel.test.tsx` covers the two panels.
`FinancialArrangementEvidenceTests` adds actual file round trips, fee-complete amortization,
separate amendment files, retained calendar and forward-curve replay, exact decimals beyond
JavaScript integer precision and malformed/tampered package refusal.
`FinancialArrangementEvidenceAdmissionTests` checks literal JSON economics before calculation:
required fields, duplicate/unknown terms, exact decimal admission, explicit zero and numeric exponents.
`FinancialArrangementEvidenceEndpointTests` exercises export, file persistence, a fresh HTTP host,
replay and the existing comparison consumer, plus cutoff/currency/permission/cancellation failures.
`FinancialArrangementEvidenceScenarioTests` adds hand-worked retained call scenarios (108,000 and
114,000 against 118,000 to maturity) and a retained prepayment scenario (interest 11,400, fee 600,
total 112,000). It covers byte-identical re-export, unchanged version 1 packets, refusal of forged
results and selections with recomputed digests, schema/presence disagreement, clipped prepayments,
non-callable selections and strict admission of the `scenarios` request member. The endpoint tests
retain a floating prepayment scenario (interest 1,250 then 631.94444444) and replay it on a host
without the curve. `Preview_ExplicitRepaymentBetweenPaymentDates_SplitsAccrualAndPaysInterestOnTheNextPaymentDate`
fixes the mid-period explicit repayment methodology, and the browser builder tests cover the
installment editor.
The browser evidence panel and API tests verify raw-byte preservation and stale-result rejection.
`FinancialArrangementCapitalizedInterestTests` adds hand-worked half and full PIK, borrower signs,
floating PIK with a zero floor, JSON and capability stability without PIK, nine refused combinations
and an evidence round trip. `FinancialArrangementBreakEvenTests` adds hand-worked rate, fee, spread,
basis-point and PIK break-evens, a binding cap, out-of-range and dearer-alternative refusals and
nine comparability refusals. `FinancialArrangementBreakEvenEndpointTests` (`Meridian.Tests`) covers
the route, PIK terms over HTTP and permissions, and `financial-arrangement-break-even-panel.test.tsx`
covers the browser solver and PIK authoring.
The [implementation assessment](../engineering/financial-arrangement-replay-assessment.md) records
the reviewed baseline, ownership, opportunity portfolio, selected scope and executed validation.
`FinancialArrangementPutAndRateShiftTests` (`Meridian.Contracts.UnitTests`) adds hand-worked put and
shift fixtures. The put fixtures cover retention to maturity, unchanged JSON without puts, year-one and
year-two puts, a below-par put, borrower signs, a call and a put on one bond, refusals and the ladder
contingency. The shift fixtures cover every shift on an observed-plus-projected floater, the
period-by-period floor and cap attribution, borrower parity, a missing curve, fully observed periods
and fixed-rate refusal. `FinancialArrangementPutAndRateShiftEndpointTests` (`Meridian.Tests`) covers
both routes over HTTP, permission refusal, and a refused curve recorded after the as-of date. The
browser `financial-arrangement-sensitivity-panel.test.tsx` covers both panels, input refusals and an
accessibility check.
