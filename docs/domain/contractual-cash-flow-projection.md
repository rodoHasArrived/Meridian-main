# Contractual Cash-Flow Projection

**Status:** calculation capability; production terms write activation remains gated
**Owner:** Security Master / Direct Lending
**Reviewed:** 2026-12-28

The shared `ContractualCashFlowEngine` projects explicit exercise scenarios and deterministic
prepayments. It reads a versioned calculation contract and request, without accessing the clock,
storage or ledger. Security Master and direct-lending adapters resolve retained source facts and
immutable curve pins before calculation. Results are always nonpostable.

## Contracts and source authority

`ContractualCashFlowContract` version 1 contains contractual origination/maturity dates, currency,
streams and exercise entries. Rates are annual fractions; exercise prices are clean percentages.
Each stream declares principal, cadence, day count, fixed/stepped or floating rate, direction,
principal exchanges, and optional explicit coupon periods/amounts, principal or notional schedules,
caps/floors, cash/PIK split, amortization and prepayment permission/penalty. `Floor`/`Cap` bound the
all-in rate. An indexed stream may also state `ReferenceFloor`/`ReferenceCap`, which bound the reference
rate before the spread is added, and `SpreadSteps`, dated spreads in basis points that apply from their
date (slices split there) until the next step. The rate order is reference, reference bounds, spread in
force, all-in bounds. These three members are written only when stated, so earlier contracts keep their
serialized bytes and input hashes; fixed streams that state them are refused.

A contract projects one currency; the [FX forward preview](#fx-forward-payments) is separate and has no contract. Retained cross-currency swap legs require separate currency-specific
inputs and are blocked rather than being relabeled or implicitly converted.

The optional `cashFlowContract` companion is readable at Bond/CD terms version 4,
StructuredCredit 5, Swap 3 and DirectLoan 2. Existing write ceilings and document stamp floors
are unchanged. The companion is decoded only at its introduction stamp and outside profile
envelopes. A stray key on an older row stays inert. Unsupported members and contract versions
refuse; existing call/put entry shapes and declared mapping v1 remain frozen. The generic terms
writer cannot activate this companion until a later reviewed write-capability rollout.
Swap leg schedule conventions likewise take effect only from their declared terms version 2;
stray convention blocks on unstamped or version-1 rows do not change projected rates or cash.
Scalar swap projections read leg currencies and conventions from the same retained source and
supported alias as the shared terms reader. Nonobject leg rows block preview before mapping;
valid aliases and source precedence are preserved.

The bounded `vanilla-irs-v1` profile now permits reviewed authoring of the existing Swap leg
conventions, without making the `cashFlowContract` companion writable. Swap remains write/read
version 4 with floor 1. Preview and retained-run requests may explicitly name `calculationProfile`;
omitting it preserves the prior route and retained hashes. The profile adapts exactly two stable
leg IDs into this same engine: opposite fixed/floating directions, one currency, equal positive
notional and explicit no principal exchange. Each leg declares cadence, day count, schedule
conventions and Percent/Fraction rate unit; spreads declare basis points. Historical resets require
dated fixings and future resets pinned forwards; an undated current index rate is insufficient.
Cross-currency exchanges, notional amortization, PIK, optionality and credit-protection payoffs
remain refused. This calculation convergence adds no posting authority or global schedule-gate lift.

Existing retained scalar terms are adapted where complete. Missing origination dates are never
replaced by effective-from dates. Factor-based balances without reconcilable history, custom loan
amortization, later drawdowns/payments without a dated history, and unsupported structures return
blockers. A request may supply an explicit `contractOverride`, marked hypothetical in evidence;
that does not amend terms or replace an assigned provider/client schedule.

## Calculation rules

- Explicit coupon periods replace generation, cover the whole term without gaps/overlaps, and
  carry ICMA reference periods where required. Adjusted dates and payment lags must agree with
  declared conventions. Generated periods use the shared kernel and preserve separate contractual,
  accrual and payment dates.
- Accrual splits at interior rate/reset, principal/notional and exercise dates. PIK capitalizes
  at accrual end. On a cash date, coupon/capitalization and scheduled principal precede redemption;
  forecast prepayment follows on the surviving balance. Full payoff ends future accrual. Unpaid
  earned coupons retain their declared payment dates after principal reduction or redemption;
  only the open period's accrued interest settles with redemption.
- A stream can state dated `Advances` that raise the balance after issue. Each accrues from its date,
  after interest and repayments due that day, and enters net cash against the stream's direction. A
  zero balance before a later advance is unfunded, not paid off. Advances require bullet or explicit
  principal without notional resets, PIK, prepayment, exercises or dated opening balances. Contracts
  without advances keep their serialized bytes and hashes. See
  [delayed draws](financial-arrangement-builder.md#delayed-draws-and-commitment-fees).
- Formula amortization supports equal principal and level payments. A recast recalculates remaining
  formula installments; preserved payments shorten the term. Arbitrary schedules cannot recast.
  Absolute notional resets cannot also carry elective balance reductions.
- European entries exercise on their start date; American eligibility is an inclusive business-day
  window; Bermudan dates recur through the kernel or use coupon payment dates when cadence is
  absent. Business notice counts exclude exercise day and use declared payment calendars, with no
  calendar fallback or implicit rolling of notice dates.
- Whole-only and pro-rata redemption use outstanding principal. By-lot scenarios require selected
  positive lot amounts. Contradictory elections are rejected. The preview service currently accepts
  hypothetical notices; a claimed retained notice blocks until a source verifier can establish it.
- `BenchmarkCurvePvV1` discounts remaining contractual cash with a pinned benchmark discount-factor
  curve plus a separately compounded spread. `BenchmarkYieldPvV1` discounts with a pinned fractional
  yield benchmark plus spread. Compounding 0 means continuous; positive values are periods/year.
  Both support maturity or an explicit par-call horizon, clean floors and accrued interest added
  once. Missing benchmark coverage or accreted value blocks. Voluntary forecasts do not reduce
  make-whole continuation cash.
- CPR uses annual survival with Actual/365 Fixed; SMM uses monthly survival prorated by calendar
  month. PSA ramps annual CPR by 0.2 percentage points per seasoning month to 6%, scaled by the
  multiplier (1 = 100% PSA), with monthly survival and explicit seasoning origin. Nonoverlapping
  dated assumptions and explicit prepayment amounts are supported. Contractual penalties remain
  separate from principal and redemption premiums.

## FX forward payments

A deliverable `FxForward` previews its two payments on the value date from its retained terms: the
base-currency `notional`, and `notional` times `forwardRate` in the quote currency, each rounded to its
currency's minor unit. The rows are undiscounted. Each states its own `currency`, and they must not be
added together. Directions are for the party that buys the base currency.

The preview needs a positive notional and forward rate; a position quantity or spot rate is not used
instead. A settlement type other than physical delivery, a past value date, and exercise, prepayment or
curve inputs are refused. Rate scenarios do not change the rows. The result has no single-currency
contract, so it cannot be retained as a run: the screen does not offer it, and the retention route answers 409
with `ContractNotRetainable`. Like every preview it cannot post. Non-deliverable
forwards are still refused: they settle one net amount that depends on a fixing.

## Shared APIs and retention

`POST /api/security-master/{securityId}/cashflow-projections/preview` and
`POST /api/loans/{loanId}/projections/preview` accept `ContractualCashFlowRequest`. The request names
valuation date, knowledge cutoff, optional horizon, rate scenario, exercise selections, prepayment
assumptions and immutable curve pins. Future floating resets require pinned forward curves;
historical resets require observed fixings. Source terms and curve versions must satisfy cutoffs.

View permission permits calculation. Invalid requests return 400, missing subjects 404, and
unavailable economic inputs return a 200 result with structured blockers and no cash events.
A record declaring the new companion blocks legacy
calculated projection/amortization rather than allowing those consumers to ignore its economics.

Omitting `rateScenario` selects `Base`. Supply one scenario per request. Supported names are
`Base`, `Up100`, `Up200`, `Up300`, `Down100`, `Down200`, `Down300` and `Stress`; individual
calculation methods can block a scenario whose economics they cannot project. The selected
scenario is part of the retained request and can be inspected when the run is reopened.

For the structured projection GET, omission of the `scenario` query parameter also selects
`Base`. Names are case-insensitive. Defined numeric values remain accepted for compatibility.
An empty value, unknown name or number, comma-separated list, or repeated query parameter
returns HTTP 400 before the projection service is called. A provider response labeled with a
different scenario yields a blocked projection with an empty schedule and the diagnostic
`ProviderScenarioMismatch`.

To retain a run, submit `{ "runId": "<uuid>", "projection": { ... } }` to
`POST /api/security-master/{subjectId}/cashflow-projections/runs` or
`POST /api/loans/{subjectId}/projections/contractual-runs`. Retention requires Modify Security
Master or Manage Direct Lending respectively, and loan writes retain the existing tenant gate.
Read the same path with `/{runId}` appended using view permission.
`GET` on the same runs path (view permission) lists the subject's retained runs, newest first, as
`ContractualCashFlowRunSummary` rows read from each packet: actor and recording time, valuation date,
knowledge cutoff, horizon, rate scenario, calculation profile, whether the contract was a hypothetical
override, assumption counts, event count, signed total net cash in the contract currency and the
retained output/source hashes. Nothing is recalculated. A packet that fails identity or output
verification is listed as unverifiable with its failure and cannot be opened; runs bound to another
tenant/company stay hidden, exactly as they are by identity. The browser workbench (asset detail
**Cash-flow scenarios** tab and the loan book) and the WPF Security passport and Direct Lending scenario
panels show this list, open a run, and compare the open run with another, so a retained run no longer
depends on its identity being copied. For a Swap security the browser workbench also offers the
explicit `vanilla-irs-v1` calculation method; the default keeps the generic retained-terms route.

Packets under `<dataRoot>/contractual-cashflow-runs/<kind>/<subject>/<run>.json` retain normalized
contract, exact request, source version/hash, results, authenticated actor and recording time.
Calendar answer snapshots, original coverage/hash and immutable curve versions allow replay without
live dependencies. Input/output hashes detect inconsistent packets. Publication uses a flushed
temporary file and write-once rename; conflicting identity retries return 409, while matching retries
return the retained packet before looking up live terms or curves. Back up these packets with the
data root. Hashes establish consistency, not an externally anchored tamper-proof audit chain.

With `SinglePrincipalAttestation:EnableDraftChecks` explicitly enabled, newly retained Security
runs bind the authenticated tenant, company, preparer and action origin. This optional context is
omitted from older packets; it is never inferred from a legacy actor string. A W14 draft check
requires a separately granted human preparer, an explicit version-2 declaration and the exact
non-postable run/source revision. It remains a preparer assertion with no approval, posting or
Verified Coverage authority. Direct-lending runs are outside this provider. Disabling the host
feature preserves historical packets and permits authorized corrective revocation of existing
assertions; it does not turn an old packet into a newly scoped draft.

Hypothetical, template-bounded arrangements (bullet, amortizing, interest-only, floating) are built
and calculated through this engine by the [Financial Arrangement Builder](financial-arrangement-builder.md),
which adds explicit rate units, fees, comparison and amendment previews without retaining anything.

This calculation lane does not execute exercises, record actual notices/payments, post forecasts,
change amortization accounting v1/v2/v3, value optimal exercise/OAS, model behavioral prepayment,
or calculate deal waterfalls. Those operations retain their existing authorities and gates.
The research-only [embedded-option study](../examples/embedded-options/README.md) values optimal exercise and
option-adjusted spread by replaying retained runs. It leaves this engine and its hashes unchanged.

## Validation

Pure arithmetic, compatibility and replay tests live in `ContractualCashFlowEngineTests` in
`Meridian.Contracts.UnitTests`. Adapter, cutoff, provider, durable packet and permission tests
live in `ContractualCashFlowPreviewTests` and `ContractualCashFlowEndpointTests` in `Meridian.Tests`.
`SecurityVanillaSwapProfileTests` covers signed fixed/floating flows and the bounded profile's
source, convention, fixing and unsupported-shape refusals.
Terms-version manifests retain all earlier versions and append only the new companion versions.

## Revolving facility preview

Lending owns the calculation and servicing history. Security Master supplies the optional security
identity on the selected loan terms. In Portfolio → Loan book, select a facility and choose
**Load facility**. View or manage permission allows a read-only scenario. A draft requires the
recorded version, terms hash and a reason. Borrower and currency come from the loan. Changes are
discarded on reload. The endpoint `POST /api/loans/{loanId}/facility/preview` accepts `asOf`,
an optional `knownAt` timestamp and an optional `draft`. It performs no command or posting.

The latest terms recorded by the cutoff apply to the entire scenario. Availability defaults to
origination through maturity, inclusive. Drafts may narrow that window. Replay applies settled
draws and applied principal in effective-date order, breaking ties by aggregate version. Repayment
restores capacity. Cancellation permanently reduces the limit. Unused commitment equals the limit
less cancellations and outstanding principal. Before activation or outside the window the drawable
amount and daily fee are zero. The annual fractional rate on drawable commitment uses Lending's
ACT/360 or ACT/365F calculation and two-decimal rounding. The result is a single day's estimate.

The synthetic USD lifecycle in `DirectLendingServiceTests` starts at 1,000,000.

| Servicing fact | Funded principal | Unused commitment |
| --- | ---: | ---: |
| Draw 800,000 | 800,000 | 200,000 |
| Repay 500,000 | 300,000 | 700,000 |
| Redraw 400,000 | 700,000 | 300,000 |
| Cancel 100,000 | 700,000 | 200,000 |
| Later evidence replaces repayment with 600,000 | 600,000 | 300,000 |

**Composition decision.** Defer a new instrument class. Three movements use existing servicing
commands directly. Two use proposed schema-1 servicing payloads on `LoanEventLineageDto` in fixtures
only. `loan.commitment-cancelled` carries a positive reduction. `loan.amount-corrected` references
one original movement and replaces its amount at the original effective date once known. Production
intake for those facts remains open. Do not also amend the gross limit for the same cancellation.
No facility balance is persisted. A separate Security Master commitment lot would duplicate
exposure and introduce capital-call semantics.

The prototype assumes one currency, one terms version per scenario and no PIK, write-offs or
restructurings. A later amendment below a historical peak can invalidate replay under that version.
Use an effective-dated cancellation for the reduction fixture. This preview confers no approval
to draw and does not change servicing capacity.
