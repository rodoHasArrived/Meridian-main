---
title: Bond workflows
status: active
owner: core-team
reviewed: 2026-12-24
audience: operators
---

# Bond workflows

Import observed holdings, compare quotations and settlement cash, plan account income, investigate
collections and explain exposure, market return and accounting income. Browser screens consume shared
services. Synthetic fixtures demonstrate Meridian contracts; live-provider verification and actual
account activation remain separate. Analysis does not establish execution or posting authority.

## Scope and entry points

Open **Accounting → Security Master → Screen bond opportunities** to start a screen before selecting a bond.
A selected bond's evidence/details also provides retained calculations, screening, comparison and accounting income. The **Portfolio cash ladder**
contains **Account bond income planning**, reviewed holding imports, risk and performance tools.
Legacy analytics panels keep their explicit calculation versions.

Account routes use `/api/ledger/books/{ledgerBookId}/accounts/{accountId}`, with canonical GUIDs and an
account-owned book in the authenticated tenant/company. The server binds scope and actors; a body
cannot move a request into another account or tenant. Follow [bounded account oversight](account-oversight.md)
for ownership, permissions and forecast provisioning. A calculation may retain a run snapshot without
posting a journal or executing a payment.

| Task | Method and suffix under the account prefix |
| --- | --- |
| Accept reviewed holdings | `POST /bond-holdings/import` |
| Analyze a bond with account pricing | `POST /bond-workflows/{securityId}` |
| Assemble account income | `POST /bond-income/preview` |
| Read/retain collection evidence | `GET /bond-monitoring`, `POST /bond-monitoring` |
| Calculate/read retained risk | `POST /bond-risk`, `GET /bond-risk/{runId}` |
| Compare screened bonds with accepted holdings | `POST /bond-holdings/overlap` |
| Save/read a comparison | `POST /bond-comparisons`, `GET /bond-comparisons/{runId}` |
| Analyze/list/read/compare asset-liability runs | `POST /asset-liability`, `GET /asset-liability`, `GET /asset-liability/{runId}`, `GET /asset-liability/{runId}/compare/{otherRunId}` |
| Read a liability CSV, check a run for duplicate financing | `POST /asset-liability-profile-import`, `GET /asset-liability/{runId}/financing-check` |
| Test/list/read portfolio alternatives | `POST /asset-liability-alternatives`, `GET /asset-liability-alternatives`, `GET /asset-liability-alternatives/{runId}` |
| Explain period performance | `POST /bond-performance` |
| Import reviewed performance transactions | `POST /bond-performance/transactions/import` |
| Preview/revalidate lot income | `POST /bond-accounting/preview`, `POST /bond-accounting/prepare` |
| Preview/prepare coupon recognition | `POST /bond-accounting/coupon-preview`, `POST /bond-accounting/coupon-prepare` |

Reference routes under `/api/reference-data/bonds` include `POST /screen`,
`POST /{securityId}/workflow`, `POST /comparisons/preview`, `POST /opportunities/screen`,
`GET`/`POST /opportunities/studies`, `GET /opportunities/studies/{studyId}`,
`POST /opportunities/studies/{studyId}/recheck`, `GET`/`POST /opportunities/studies/{studyId}/monitor`,
`POST /opportunities/studies/{studyId}/monitor/review`, `GET /connection-readiness` and
`GET`/`POST /market-observations` and `POST /market-observations/csv`. `POST /identifier-discovery` preserves competing bond FIGIs;
`POST /fred-observations/import` performs the reviewed typed intake below, and
`GET /provider-responses/{contentSha256}` reopens the exact retained provider JSON within its original
tenant/company scope. Use account routes for account-specific pricing or retained results.

## Check portfolio funding before settlement

Open **Portfolio → Cash ladder**, select the scenario and apply a minimum cash balance.
The default threshold is zero. Use the portfolio scope and a single currency. The ladder
requires confirmed opening cash, holdings and projection inputs. Missing evidence, an
unsupported account filter or a currency mismatch prevents a funding conclusion.

The cash line shows bucket closes. **Lowest daily cash** includes the opening observation
and the balance after netting all settlements on each date. The earliest tied minimum wins.
**Additional funding required** is the amount needed at opening to keep every modeled
balance at or above the threshold. It is the largest shortfall, never the sum of daily
deficits. Equality is safe. First recovery is the first return to the threshold or higher
after the first breach. A later breach is possible. A deficit at opening can recover on
the as-of date. The model does not resolve intraday sequencing or initiate a transfer.

For example, USD 100,000 at opening, a USD 150,000 payment on day 3 and an equal receipt
on day 6 close the week at USD 100,000. The low is USD −50,000 on day 3. Maintaining a
USD 10,000 reserve requires USD 60,000. Select **Inspect flows on the minimum date** to
see the payments and receipts that settled that day. For a low at opening, review the
opening cash source instead. Select the chart bar for the full bucket.

**Vs end of last month** in the browser and **Run Cash Flow** on desktop show both
periods' thresholds, daily minima, funding requirements and dates. Desktop uses the default
portfolio query. Each period starts at its own as-of date. Read the comparison notes for
historical terms coverage. A blocked period yields reasons for the affected side and no
amounts or variances. Distinct valid currencies cannot be compared without conversion.
Account forecasts retain their separate native-currency schedules and replay format.

## Import holdings and terms

1. Use the versioned fixed-income workflow integration template. Retain original payloads, apply
   mappings, resolve account/Security Master identities and complete reconciliation-staging handoff
   review. Mapping alone does not publish holdings.
2. Declare currency, coupon units, day count, calendars, payment/exercise terms and floating/inflation
   conventions. The workflow template removes the older currency fallback. Reference observations
   still use normal Security Master governance.
3. Accept the complete reviewed population using connection/run IDs, account, batch, as-of date and
   revision. Corrections name the superseded batch. A partial run cannot become a full snapshot.
4. Check normalized clean/dirty values and retained source identities. Exact retries preserve the
   original result; conflicting identity/content, missing history and competing revisions block.
   An accepted empty full snapshot explicitly means a flat account. Submit flat statements through
   canonical statement intake: the reviewed-row bridge requires a nonempty reviewed population and
   never infers a flat account from missing staged rows.

Full-snapshot acceptance also checks the completed source run, its staging and quarantine counts,
and unresolved account attribution. Reviewing, ignoring or requesting replay of a rejected row
does not supply its missing holding economics. A replay containing only former rejects cannot
replace the complete statement: ingest and review the complete corrected population in a new run.
Only positively identified, authenticated other-account rows can be excluded from this account's
completeness check. Transport or pagination failures remain blockers.

The workflow-v2 catalog now offers manifest revision 3 with optional explicit family terms for
reviewed source evidence. Exact revision-2 mappings and replay remain available. Staging these
fields does not publish Security Master terms: canonical reference changes retain their own
governed intake and review, and missing canonical terms remain visible coverage gaps.

Holdings declare original/current face, principal factor, inflation ratio, quote basis, clean/dirty
quotation, accrued interest and nominal/indexed invoice basis. Current face equals original face
times principal factor; inflation is separate. Prices can be percent of current face, percent of
original face or currency per current face. Fees remain separate. Reported clean/dirty values must
reconcile at currency cash precision. Original provider values and mapped JSON remain evidence.

IB average-cost placeholders are labelled `CostDerived` and cannot establish observed marks.
Broker snapshots preserve supplied accrued interest. New balance snapshots use
`brokerage-sync:<provider>:disjoint-components-v2`. When every position supplies an accrual amount
and an explicit balance currency, securities exclude signed accrued interest so the components
reproduce provider equity. Missing amounts or currencies leave the full remainder unallocated.
Original position evidence, retained snapshots and legacy performance arithmetic remain unchanged.
A broad provider `Bond` flag does not prove reference, valuation, fixing, entitlement or execution
readiness.

## Compare quotes and supply market inputs

Screen retained bonds by issuer substring, maturity range, currency, coupon kind, call protection and
agency-specific rating labels. Reference knowledge-time limitations and missing evidence remain
visible. An absent rating remains unavailable, and a screen that requires an exact rating shows
missing and conflicting evidence in its coverage gaps.

- **Save filters in this browser** stores one filter configuration for the signed-in operator's
  workstation session profile. **Restore saved filters** restores the configuration without making
  a request. A blank knowledge cutoff resolves to the time of each run.
- Select two to ten bonds and open the comparison. The first selected bond is the primary. The
  selection and effective criteria stay fixed when the screen is rerun. The date-only screen feeds
  an economic instant at 23:59:59 UTC for prior dates and the current UTC instant for today.
  The screen's knowledge cutoff is preserved exactly.
- Review quote input coverage for each selected bond. For each peer, enter a manual clean quote per
  100 of current face or load that bond's retained market evidence and explicitly select an observation.
  Review its source, dates, currency, category, basis and original settlement; no provider or price is
  automatically chosen. After selecting any retained quote, explicitly choose its nominal or
  inflation-indexed real workflow basis; the observation's clean/dirty metadata is a separate
  convention and does not determine that choice. Manual prices initially use nominal basis; verify
  that assumption and change it when appropriate. Enter fees in the bond's transaction currency. Manual
  peer quotes use comparison settlement; retained observations carry their own original settlement.
  Editing a manual price or changing the pricing account or book clears the affected retained selection.
  Changing the economic or knowledge cutoff also clears selected observations. When the primary
  selection is cleared by a scope or cutoff change, its original quote settlement and selection
  receipt are cleared; enter a settlement or select evidence again.
  The shortlist's economic and knowledge cutoffs are fixed; opening a new shortlist starts fresh.
  The primary can also use a manual
  assumption, retained observation or, where supported, curve valuation.
  Values use the same original face and comparison settlement, and remain in each bond's currency.
- This is **quote input coverage**, not a valuation readiness check: listed or selected evidence has
  not been validated against the cutoffs, terms, units, currency, fixings or curves. Calculation
  enforces those requirements and may block or return partial coverage. Failed evidence loads are
  unavailable, not proof that no evidence exists. A retained quote is not execution authority.
- **Retain calculated comparison** uses the authorized account and book to calculate and save the
  inputs, result and researcher-supplied screening criteria. The account result can differ from an
  unscoped preview. An account-scoped preview must be saved to that same account and book. Reopen
  the comparison with the retained ID to inspect the original members and criteria.
  The stored request preserves the selected membership even if an individual calculation becomes
  unavailable. The criteria describe the researcher's selection and the reference screen cannot
  verify when its terms were recorded.

### Import market inputs from a CSV file

Use this for a source Meridian has no connector for: a pricing vendor's evaluated prices, a
custodian's factor file, an agency's ratings. Open **Retained quotes, fixings and market inputs**,
then **Import market inputs from a CSV file**. State the source once for the file: an identifier
(lower-case letters, digits and hyphens, the same for every file from that source), its name, and a
delivery reference (the file name when left blank). The panel offers a template.

| Column | Rule |
|---|---|
| `kind` | Required: `Quote`, `Fixing`, `InflationIndex`, `PrincipalFactor` or `CreditRating` |
| `seriesKey` | Required. A reference index uses its contractual series name, such as `SOFR` |
| `economicDate` | Required, `YYYY-MM-DD` only |
| `unit` | Required: `PercentOfPar` or `CurrencyPerUnit` for a quote, `Percent` or `AnnualFraction` for a fixing, `IndexLevel`, `PrincipalFactor`, `Rating`. Never inferred from the size of a number |
| `value` | A plain number such as `99.875` or `-0.25`. Blank only for a rating. A blank is never read as zero |
| `securityId` | The Security Master identifier. Required for a quote, factor or rating |
| `currency` | ISO code. Required for a quote |
| `rating`, `ratingAgency` | Required for a rating, blank otherwise |
| `quoteCategory`, `priceBasis`, `settlementDate` | Required for a quote: `EvaluatedValuation`, `ReportedTrade`, `IndicativeQuote` or `ExecutableQuote`; `Clean` or `Dirty`; the settlement date the price is for. A price is never assumed to be clean |
| `availableFace`, `providerYield`, `providerYieldConvention`, `pricingSourceId`, `observedAtUtc`, `expiresAtUtc`, `settlementBasis` | Optional quote details. A yield must name its convention. Times are UTC, written `2026-11-30T16:00:00Z` |
| `observationKey`, `revision` | Optional. Without a key, an observation is identified by its kind, series, security and date (and, for a quote, its category and basis). `revision` defaults to 1 |
| `publishedAtUtc`, `sourceVintageDate` | Optional |

The file must be UTF-8, comma-separated, at most 10,000 observations and 4 MB. A longer file is
refused whole, never read as its first part. Thousands separators,
decimal commas, exponents, other date formats and unknown columns are refused.

**Check file** reads the file and stores nothing. It lists each row as **New**, **Correction** or
**Already stored**. **Store N observations** is offered only after a check with no refusal, and any
edit to the file or the source discards the check. The store step names the checked file by its
SHA-256, and the server refuses any other text. The source fields are locked while a request is in
flight. Any refused row refuses the whole file and lists
the rows, so a partly read price file is never stored as if complete.

- A row whose observation, revision and facts are already stored is **Already stored**, even when a
  later file delivers it again. Nothing is written for it and the first delivery stays its evidence.
  `4.31` and `4.310` are the same fact. When a stored row has since been corrected, a warning names
  the row and the correction, which stays in force.
- A row that changes a stored observation at the same revision is refused, with the stored value and
  the revision to use. Give the next `revision` to correct it; the earlier revision stays readable at
  its knowledge time.
- A correction keeps its kind, series, security and date. Use another `observationKey` for a
  different observation.
- Each stored row carries the SHA-256 of the file's text, the delivery reference, the operator and
  the time. A file from another source is a separate set of observations: two sources that disagree
  on a fixing are both kept, and the workflow still asks for a source selection.
- A fixing, index level or factor dated after today is refused as a forecast.

Storing a file selects no valuation price, changes no bond terms and posts nothing to the ledger. It
needs the permission to change Security Master.

### Price and order matching bonds

After **Screen comparison bonds** runs, **Price and order matching bonds** evaluates every bond those
filters match, up to 100, on quotes Meridian already retains. It answers which bonds yield enough at one
settlement date, and which cannot be judged.

1. Choose the settlement date, the kinds of quote to accept, the oldest quote allowed and, if you want
   only one, a provider.
2. Enter a minimum or maximum for any of: yield to worst, yield to maturity, yield over funding, spread
   to curve, duration and quoted clean price. Enter rates as percentages. Blank criteria are ignored.
3. For yield over funding, enter your own annual effective funding rate and its currency. It is subtracted
   from yield to worst. Haircuts, margin, funding term and resets are not modelled.
4. Choose the figure to order by and what to do when a figure is missing.

| Standing | Meaning |
| --- | --- |
| Qualifies | Meets every criterion on every eligible quote |
| Does not qualify | Fails a criterion on every eligible quote |
| Depends on the quote | Meets the criteria on one eligible quote and fails on another |
| Not enough data | Priced, but a figure a criterion needs is unavailable; the reason is shown |
| No usable quote | Nothing retained is recent, timed, accepted and in the bond's currency |

- **No provider is chosen.** The latest quote of each provider and category is read. An older quote never
  replaces a latest one that is stale or expired. A bond whose quotes give different figures is not
  ordered until you name a provider.
- **Order stays within one currency and cash-flow basis.** Yields on forecast floating coupons are ordered
  apart from yields on contractual cash flows. Ties share a position.
- **Cutoffs apply to quotes and terms.** A quote recorded, published or timed after the cutoffs is not
  read. A bond is left unjudged when the terms recorded by the knowledge cutoff are not the version the
  filters matched.
- **Settlement is not guessed.** A quote for another settlement date needs a retained discount curve to be
  moved. Without one the yield is unavailable. Spread and duration always need that curve.
- **Inflation-linked bonds are not priced here**, because a retained quote does not say whether it is real
  or nominal. Use the comparison, where you choose.
- **Excluded issuers** are flagged and kept off the shortlist. A bond with no recorded issuer is flagged
  too, because the list cannot be checked against it.
- A population over 100 bonds, or one that cannot be searched to the end, is refused rather than shortened.

**Compare selected bonds on these quotes** opens the comparison below with the same cutoffs, settlement
and quotes. A bond with several quotes opens without one, for you to choose.

**Save study** retains the reviewed result for the company: criteria, bonds, quotes, figures and reasons.
The server repeats the calculation first and refuses if the evidence has changed. Saving needs permission
to manage strategies or modify the Security Master. A study is never rewritten. **Recheck the same
criteria** runs them at a later date and lists bonds that now qualify, no longer qualify, or can no longer
be judged, each with its figures and quotes before and after. A bond that lost its quote is listed as
unjudged, not as failing. Nothing here places an order, changes a holding or selects a valuation price.

#### Recheck a study every weekday

Open a saved study and choose **Recheck every weekday**. The server repeats its criteria once a day for the
last completed weekday, using what is known at that moment.

- **Settlement** keeps the study's lag in weekdays: a T+2 study stays two weekdays out over a weekend.
  Market holidays are not known, so a holiday can leave bonds unjudged for a day.
- **Each change is reported once.** Bonds are compared with their last judged standing. A bond that loses its
  quote is reported once as no longer judged. If it is quoted again and fails, that is then reported.
- **Review.** A change or a failed run adds one item per study to the operator inbox for people who may view
  the Security Master in the same company. **Mark reviewed** clears it. Later runs stay unreviewed.
- **Failures** are recorded with their reason, once a day, and do not stop other studies. A damaged schedule
  file is reported in the inbox and not run.
- Turning a schedule on or off, and marking it reviewed, need permission to manage strategies or modify the
  Security Master. The saved study never changes. The last 30 runs are kept.

#### Check against an account's holdings

**Check against an account's holdings** compares every screened bond with the account's accepted holdings at
the screen's own dates. It needs ledger read access to that account and book. For each bond it shows the face
held, other bonds held from the same issuer, and the issuer's share of the account's bond face in that currency.

- Shares use gross current face, so a short position adds to exposure. They exclude any purchase, and nothing
  is converted between currencies.
- The share is not available when a holding in that currency has no recorded issuer or cannot be identified as
  a bond, because it would be understated.
- Issuers match on the exact recorded name. Affiliates and renamed issuers are not combined.
- No accepted snapshot is reported as unknown, never as holding nothing. Older holdings show their date.
- The optional limit only flags. It does not block, reserve or approve anything.

#### Desktop

**Accounting → Bond opportunities** on the desktop uses the same routes for screening, studies, schedules and
holdings. Inbox items for bond studies open it. The side-by-side bond comparison remains in the browser.

### Screens dated in the past

A screen with a past date shows the terms that applied on that date, using what is known now. Later
corrections are therefore included.

- A bond that had no terms on that date is left out and listed as a gap.
- A bond whose maturity on that date was outside the range is left out.
- Candidates are found by their current maturity. A bond that matched only under earlier terms can be missing.
- If a bond's terms have changed since, pricing says that the screen matched a different version and gives
  no figures.

### Call protection and quote evidence

Call protection considers future European and Bermudan exercise dates relative to the screening
date. An expired discrete exercise does not remain an eligible call. Continuous rights, unmatched
summary dates and unsupported or calendar-dependent grids keep conservative eligibility or an
explicit coverage gap. Eligibility never establishes that an issuer has issued a call notice.

Retain quote category (evaluated valuation, reported trade, indicative or executable quote), clean/dirty
basis, unit, source, observation/publication time, original settlement, optional size/expiry and
provider yield/convention. Imported yield remains distinct from Meridian's calculated yield.
Set **Economic date and time (UTC)** to the intended intraday cutoff. Selecting a retained quote
keeps both the economic cutoff and the independent knowledge cutoff unchanged; a quote observed
after the economic cutoff remains unavailable. Comparison and original settlement remain dates.
New calculations use `bond-workflow-v3`, retaining v2's active and deferred accrual separation.
Its contractual accrued interest covers the active accrual
period; `deferredCouponInterest` separately retains fully earned coupons awaiting their contractual
payment dates. Invoice accrued interest includes the transferred entitlement and any ex-coupon
adjustment. Final-payment exercise scenarios replace the natural residual balloon once while
retaining coupons and explicit principal installments. Retained `bond-workflow-v1` and v2 results
replay their original arithmetic, including v1 requests without an explicit model pin. Adopted
`bond-income-accrual-v2` accounting remains pinned to workflow v2; a new analytical default does not
change an acquisition election.

Analytical workflows return `MandatoryRedemptionTermsUnsupported` for any non-null
`mandatoryPutDate` or `preRefundDate` in retained asset terms, including `profileFields`.
Past, current, future and malformed values all remain unsupported: a scalar date does not establish
redemption consideration or entitlement, and a maturity-only valuation cannot replace that contract.

An existing price-selection receipt remains the pricing authority: pair it only with matching typed
source, observation time, value and unit. A matching number alone is insufficient. New selections carrying quotation evidence also require the exact clean/dirty convention, per-100 basis, settlement date and `quote.settlementBasis`; import matching typed metadata before replay. Expired liquidity
is flagged. Settlement normalization needs retained curve coverage and a uniquely calibrated spread;
an old date is not given an invented carry factor. Confirmation cash is an evidenced comparison input.
Workflow v3 rounds the current dirty-quote consideration first, including any modeled settlement
adjustment, then derives clean cash after rounding signed accrued interest. Fees round separately;
original quote evidence and unrounded yield calibration remain distinct.

Typed market observations distinguish fixings, inflation levels, principal factors, ratings and
quotes. Keep provider/series identity, economic date, revision, source hash/reference and any
publication/vintage date; the server assigns recording time. Exact-date fixing queries do not
substitute yesterday's value. Workflow requests bind the input role explicitly: an inflation level
cannot become an annual fixing because its series name matches, or vice versa. Existing custom
legacy observation sources retain their original source contract. Future index/factor values belong to forecast curves.
Workflow v3 admits observed inflation levels only on or before the economic cutoff, even when later
knowledge includes their realization; future months require the eligible inflation curve. Explicit
v1/v2 receipts retain their original lookup arithmetic on replay, and adopted accounting stays on v2.

FRED's typed method retains declared series units, vintage dates and missing observations separately
from synthetic OHLC compatibility. A vintage day does not prove an exact publication-time instant.
Both typed observation paths charge each transient retry to the provider budget; named-client
retries do not multiply requests, and HTTP 429 records its cooldown without retry.
Benchmark yields never automatically become discount factors. OpenFIGI ISIN/CUSIP discovery removes
the Equity default for durable identifiers and preserves competing bond FIGIs for resolution;
equity ticker discovery retains its existing scope.

For operator-triggered FRED intake, first retain this binding JSON in the authenticated tenant/company's
Evidence Vault with subject kind `provider-trust` and subject ID `fred`. Independently accept its exact
content hash. The binding key names an immutable mapping; changed mapping bytes cannot overwrite an
already retained observation revision.

```json
{
  "schemaVersion": 1,
  "kind": "bondFredSeriesBinding",
  "bindingKey": "official-sofr",
  "seriesId": "SOFR",
  "indexName": "SOFR",
  "observationKind": "Fixing",
  "unit": "Percent",
  "sourceName": "New York Fed via FRED",
  "currency": "USD"
}
```

The intake request supplies only `evidenceUri`, `documentId`, `from`, `through` and `vintageDate`.
It uses the configured FRED adapter key, retains typed observations with the binding's evidence hash,
archives the exact returned JSON text and UTF-8 SHA-256, reports missing dates and rechecks review after
fetching. Each observation names its first retained response hash; identical rows fetched in another
window preserve that original evidence while the additional response is also archived. Scoped source
reads verify content; repeated intake refuses a missing or changed original response. Inflation bindings use `InflationIndex`
and `IndexLevel`; quote/curve mappings are refused. Discovery accepts `identifier`, `identifierType`
(`ISIN` or `CUSIP`) and optional supported bond `marketSector`; it returns candidates without changing
Security Master. These operator methods retain `LiveUntested` until separately evidenced live runs.

Use existing Security Master curve definitions and immutable published versions. A definition's
`ratePolicy` is write-once: omitted/`LegacyNonNegative` preserves nonnegative-rate admission;
`SignedRates` explicitly permits signed forwards and strictly positive discount factors that may
exceed one or rise between pillars. Define a new curve key to change policy. Pin calculation roles
as `Discount`, `Forward:<index>` or `Inflation:<index>`. Retain version/hash and economic/recorded dates.
Automatic selection admits definitions known at the knowledge cutoff and retains the resolved
curve/version pins for replay; later catalog additions do not change those selections.
Receipts that used a definition created after their knowledge cutoff require source review and
a new calculation; replay refuses that look-ahead evidence.
Negative coupons remain obligations unless a contractual floor applies; no missing floor becomes zero.

Connection readiness separates implementation, exact connection configuration, input-specific
entitlement and evidence. `SyntheticVerified` proves synthetic contracts. `LiveUntested` remains
honest after a successful login check; `Unsupported` means no typed workflow adapter supplies the
input. Configure applicable identifiers/terms/holdings/pricing/fixing/inflation/curve/factor/rating
entitlements without treating one category as permission for another.

## Plan and collect account income

Select planning dates, economic/knowledge cutoffs and retained opening cash; a twelve-month window
answers annual income questions. Plans use accepted scoped holdings and actual face/factors, never
Security Master inventory as a substitute for owned quantities. Native ladders stay separate.
Base-currency totals need retained dated directed FX; there is no 1:1 or inverse-pair fallback.
Missing or excluded inputs remain visible.
Principal installments and residual balloons sharing one obligation identity are combined before
native-currency cash rounding, so planning and monitoring capture retain one payable amount.

Accepted face and purchaser ex-coupon flows do not establish continuous holder coupon rights.
A detached-coupon result blocks decision-ready planning and fresh monitoring capture. A
`bond-workflow-v1` future zero-interest coupon interval without an entitlement marker requires an
explicit `bond-workflow-v2` or v3 refresh or reconciliation of holder rights; a refresh does not itself
prove detached-coupon ownership.
Previously retained unpaid coupons remain signed claims when overdue, inactive or absent from a
later holdings snapshot. Only validated gross allocations of observed payments settle their residuals; a
payment date or offsetting long/short quantities do not establish settlement or a right of setoff.
New obligation identities use invariant dates. A historical calendar-based identity is reused only
when its exact scoped payment/accrual hash exists in retained history; competing identities block.

Simple floaters need exact observed resets for elapsed periods and eligible forward inputs for future
resets. Compounded overnight coupons also require fixing calendar, lookback, observation method,
weighting and lockout; midperiod overnight principal changes remain unsupported. Inflation requires
base level, lag, interpolation and any contractual coupon/redemption floors. Factor history must
reconcile with dated principal cash. Signed coupon obligations are first-class throughout the new model.

Monitoring must use the exact server-retained plan's obligations. Retain a stable run ID, actual
payments, allocations, deductions, receipt revisions and watch observations. Account-supplied cash,
tax/fee, FX and notice observations use the supported typed account source JSON with exact bytes and current independent
accepted Evidence Vault review. A URI or hash alone does not establish financial authority.

Planning also joins retained tenant rating and principal-factor observations to the accepted held
securities at the pinned economic and knowledge cutoffs. Monitoring captures recheck the exact market
rows and holding factors. The watch keeps each agency, provider and revision, identifies conflicting
sources and links affected obligations. Ratings remain watch information. Factor conflicts and
superseded calculation dependencies block decision-ready cash forecasts until source review and a
refreshed calculation resolve them. Earlier snapshots remain available for comparison and replay.

Reset monitoring shows the current signed whole-coupon estimate and, when a prior retained estimate
exists, its total change for that security and payment date. An unknown prior estimate stays unknown.
Daily overnight resets show their index rates separately; one coupon-revision item reports the total
change across all refreshed inputs. Contractual caps, floors, held face and payable currency rounding
come from the shared bond model.

Expected/actual status exposes overdue, partial, short, overpaid and unexplained cash. Revised receipt
dates retain original obligations and remain valid history after their dates pass. Unpaid residuals
age from the evidenced revised date. Overdue residuals do not become spendable simply because they were
forecast. Positive coupons create receivables; negative coupons payables and signed outflows.
New monitoring snapshots use `bond-monitoring-v3`, with invariant amounts, percentages and dates in
watch text and identities. Historical monitoring v1/v2 keeps its original rules and stored bytes.
Legacy replay requires an exact match of the complete serialized snapshot, including financial
fields, source identities and watch text, under the current rendering settings or a bounded renderer:
invariant, `en-US`, `fr-FR`, `de-DE`, `th-TH`, `ar-SA` or `fa-IR`. No fields are ignored and no original
culture is inferred. Unsupported custom output requires the original rendering settings before
history can reopen or a new capture can be created. Native forecast requests select
`account-cash-forecast-v3`; historical native forecast v2 snapshots keep their original replay.
Captured exceptions enter existing reconciliation casework. Later source-clearing evidence does not
automatically resolve, sign off or reopen a governed case; use the existing casework commands.

## Record and use an exercise notice

Use this when an issuer calls a bond, or a holder puts it, and you hold the notice. An approved notice
lets a cash-flow scenario treat the exercise as noticed instead of hypothetical. Recording and approving
post nothing and redeem nothing.

You need **Modify Security Master** to record or decide. Two operators are required.

1. Open **Portfolio → Asset detail**, select the security, then **Cash-flow scenarios**.
2. Select **Preview scenario**. This loads the call and put dates from the retained terms.
3. Under **Exercise notices**, select **Record a notice**. Enter the dates, the price per 100 and, if
   stated, the amount. Choose the source document to fill in its SHA-256. The file is not uploaded, so keep it.
4. A different operator opens the item from the operator inbox, checks their copy of the document, and
   selects **Approve notice** or **Reject notice**. A rejection needs a reason. A decision is final.
5. Preview again. When **Retained terms** says **Matches**, select **Use in scenario**, then **Preview scenario**.
   The exercise result names the approved notice.

| What you see | What to do |
| --- | --- |
| **Differs** under Retained terms | Compare the document with the retained terms. Correct whichever is wrong; a wrong notice is rejected and recorded again. |
| The knowledge cutoff moved | The scenario's cutoff was before the approval, so it moved to the approval time. To see what was known earlier, set it back and clear the exercise. |
| `NoticeEvidenceUnverified` | Read the reason shown. Your selection is kept, so you can correct it and preview again. |
| **Exercise notices unavailable** | A retained record could not be read. Repair or restore `exercise-notices` under the data root before relying on the list. |

## Explain risk and performance

Risk uses actual face/factors with security, issuer, currency and maturity coverage. Parallel rates,
dated curve pillars and spread widening are analytical scenarios. Rate DV01 reprojects future
floating income; CS01 changes discount spread. Retain run IDs for risk/comparison retrieval.

### Check bond analytics with a second engine

Select **Independent check** in the browser **Bond analytics** panel, or add `independentCheck=true` to
`GET /api/reference-data/bonds/{securityId}/analytics`. The QLNet schedule check rebuilds fixed, zero-coupon
and floating (`bond-analytics-v3`) bonds from their declared terms. It never changes the Meridian figures.

For a floating bond, **Independent floating resets** lists each remaining reset: observed or projected,
index rate, spread and coupon rate on both sides. Start there when the check diverges. A wrong index can
hide behind a cap or floor while every payment still matches.

- **Agreed** means both engines reached the same figures from the same retained fixings and curve. It does
  not show that those inputs are right or that future resets will match the curve.
- **Not comparable** states what is missing or unsupported: for example a missing observed fixing, a curve
  rate above 1 (ambiguous unit), a long stub, or a simple-yield coupon bond. Correct the retained evidence or use another check.
- Caps and floors are compared at intrinsic value. Neither side values their volatility.

### Compare simultaneous rate and spread stress

In **Portfolio cash ladder → Account bond income planning → Portfolio rate and credit risk**,
enter the account, book and economic date, then enter the parallel rate rise and spread widening
in **basis points**. One hundred basis points is a rate change of 0.01. Select **Include combined
rate and spread shock** and calculate. New browser runs select this option initially; old retained
runs keep their original choice. The existing four scenarios remain available, and the option
adds `rates-and-spreads-up` using both entered shocks together.

This is hypothetical instantaneous full revaluation through `BondWorkflowService`, not a
duration-only adjustment, an investment forecast or an accounting remeasurement. The service
reuses the baseline-selected model, Security Master terms version, curve versions, settlement
date and accepted holding quotation. A nonzero credit-spread shock needs an admissible,
uniquely calibrated quote spread. Missing or changed inputs make the affected comparison
unavailable. Future floating coupons follow the existing model's reset and cap/floor rules;
already-observed resets stay fixed.

Scenario values reprice **scheduled cash flows**. They do not model changes in call, put or
prepayment behavior under stress and are not option-adjusted. Separate exercise-yield diagnostics
do not adjust scenario present value. The result inspector retains and displays this limitation;
complete calculation coverage describes the declared model, not comprehensive instrument risk.

The comparison table shows each currency separately. Known baseline value, scenario value and
change use **the same covered positions within each row**. Different scenario rows can cover
different subsets, so their totals are not automatically comparable. When no position can be
compared, amounts are unavailable. Excluded source holdings remain listed, including their
identifiers, currency and reason. An incomplete source population prevents a complete coverage
claim even when every displayed security row has a price. Zero known value remains zero.

The combined result explains three monetary effects, all in the position's native currency:

- Rate effect = value with the rate shock alone − baseline value.
- Spread effect = value with the spread shock alone − baseline value.
- Interaction = combined change − rate effect − spread effect.

Interaction preserves nonlinear repricing effects. This decomposition is an explicitly defined
comparison, not a unique causal allocation. It is unavailable unless the baseline and all three
shock values are comparable. Aggregate attribution uses the combined row's covered population;
do not add standalone portfolio totals with different coverage. The browser displays server
amounts and performs no pricing or aggregation.

For an independently calculable example, consider a synthetic one-year zero-coupon holding
with USD 100,000 face and baseline value, an exact 365-day ACT/365 horizon and a flat discount
curve of 1. A +100 bp continuous rate shock values it at USD 99,004.9833749168. A +50 bp spread
shock values it at USD 99,501.2479192682. Both together value it at USD 98,511.1939603063:
`100000 × exp(-(0.01 + 0.005) × 1)`. The combined change is USD −1,488.8060396937, and
interaction is USD +4.9626661213. The engine's actual precision and underlying instrument
conventions apply; these assumptions do not describe every bond.

### Inspect retained scenario evidence

Keep the returned scenario ID and use **Reopen retained risk scenario**. The executed-assumptions
inspector shows the stored shocks and dates; position evidence includes model, terms, curve and
accepted quotation references. The existing account/book/tenant authorization still applies.
The write-once snapshot store returns the saved result after source information changes and
refuses different content under the same run ID. Reopening is inspection of retained evidence;
it does not certify self-contained offline replay or independently validate market data.

`includeCombinedRateSpread` is an additive request field. Missing/false preserves the original
four-scenario result. `scenarioAnalysis` and `rateSpreadAttribution` are optional result metadata;
legacy snapshots are not rewritten and do not acquire invented totals. New combined analyses
identify this composition methodology as `bond-portfolio-stress-v1`, independently of the
underlying bond calculation version. No database migration or automatic financial action is
introduced. WPF authoring and retained-run browsing remain follow-up under `W8-WPF-PARITY-001`.

The [scenario assessment and delivery contract](../engineering/plans/financial-scenario-resilience.md)
records the reviewed baseline, validation and remaining opportunities.

Performance starts from accepted closing marks and signed actual cash over `(periodStart, periodEnd]`.
Buy/sell settlement cash is distinct from coupon/principal collections. Sequential effects are
carry/roll, rates, spread, inflation, collection/cost differences, FX and an explicit residual.
Attribution depends on this order. Unavailable components remain unavailable; unexplained change
is not assigned a convenient cause. Accounting amortization/indexation is reported separately.

Complete reviewed trade/cash populations are required before certifying native economic P&L.
Flat boundary statements do not prove zero roundtrip trades. Net face changes must reconcile to
reviewed trade/redemption quantities; unexplained gifts/transfers cannot become investment profit.
Model attribution can be unavailable while native P&L is known. Missing dated FX blocks base
translation while preserving available native results. Current cash/FX source reviews are rechecked.

### Reviewed transaction source JSON

Retain this schema as an account Evidence Vault document. Replace synthetic identities below with
actual canonical account/book/bond IDs and accepted boundary batches. Coverage binds the exact
interval and `holdingBasis: "Settled"`; another position basis is not silently treated as settled.
The source system/reference must agree with vault document metadata.

```json
{
  "schemaVersion": 1,
  "kind": "bondPerformanceTransactions",
  "accountId": "09f59b67-e8ce-46ad-b5af-a90495720d31",
  "bookId": "654f5a09-acd5-4881-896f-600649b2a16c",
  "periodStart": "2026-01-01",
  "periodEnd": "2026-07-01",
  "revision": 1,
  "sourceDomain": "SyntheticCustodian",
  "sourceEntityId": "statement-2026-H1",
  "completeTradePopulation": true,
  "completeCashPopulation": true,
  "holdingBasis": "Settled",
  "openingHoldingsBatchId": "62a5c5f8-16ef-48cb-8558-dc0ec519db09",
  "closingHoldingsBatchId": "51e266cf-9ba5-4bd5-88b0-932c412c2222",
  "tradeCash": [
    {
      "transactionId": "buy-1",
      "securityId": "a578240a-f966-41ca-a4ce-d72db10b7f5a",
      "cashDate": "2026-02-01",
      "amount": -1000,
      "currency": "USD",
      "kind": "Buy",
      "originalFaceDelta": 1000
    },
    {
      "transactionId": "sell-1",
      "securityId": "a578240a-f966-41ca-a4ce-d72db10b7f5a",
      "cashDate": "2026-03-01",
      "amount": 1020,
      "currency": "USD",
      "kind": "Sell",
      "originalFaceDelta": -1000
    }
  ],
  "paymentVersionIds": []
}
```

Transaction IDs are unique; `amount` and `originalFaceDelta` are required, never defaulted from absence.
Ordinary buys have negative settlement cash and positive face change; sales reverse the signs.
`PrincipalRedemption` removes face without duplicating collection cash: use `amount: 0` and an exact
`paymentVersionId` linked to retained principal collection. List all active interval payments in
`paymentVersionIds`; an empty list proves zero receipts only with a reviewed complete population.

Independently accept the exact hash through existing document review, then import only `evidenceUri`
and `documentId` through the transactions-import command. Caller amounts/completeness flags in that
command cannot replace source bytes. Corrections advance the source revision without moving its
window. Current review/hash, accepted batches, canonical bond identity and active payment IDs are
rechecked. Conflicting sources, revoked evidence and changed batches require correction/review.

## Compare assets with liabilities

**Asset-liability analysis** (in the Portfolio cash ladder, below the risk tools) compares the account's
accepted bond holdings with a liability profile you supply. The current methodology is `alm-analysis-v5`.

- **Exact JSON inputs.** In the analysis and dedication forms, quote amounts, prices, limits
  and rates as plain decimals (for example, `"9007199254740993.01"`). Use whole days for
  timing shocks. For unquoted numbers the forms require a browser that exposes the original
  digits. Write out exponents in full. Leave an unknown payment as JSON `null`.
  The analysis, dedication and alternatives APIs reject decimals that would round or underflow
  during input conversion with HTTP 400 before saving a run. Correct the input and retry.
  These checks cannot recover digits already lost upstream or revise earlier runs.
- **Liability profile.** A JSON population with `profileId`, `name`, `version`, `source`, stated
  `assumptions` and `flows` (`flowId`, `paymentDate`, ISO `currency`, positive `amount` or `null` when
  unavailable, `basis` `Contractual` or `Projected`, `category`). Projected flows require stated
  assumptions; Meridian does not generate mortality, lapse, benefit or withdrawal assumptions and treats
  external actuarial projections as analysis inputs, never confirmed obligations. The analysis
  counts only the liabilities in the profile. It warns about payments Meridian already records but never
  removes one; see [import and duplicate check](#import-liabilities-from-csv-and-check-for-duplicates).
- **Funding ladder.** Per currency, settled opening cash (one sourced row per currency with an
  optional `minimumReserve`) plus scheduled asset receipts minus liability payments, in monthly,
  quarterly or annual buckets. Reserve checks use each dated end-of-day balance, including the
  analysis start. Receipts and payments on the same date net together. The calculation cannot
  resolve intraday settlement order. Earlier unpaid liabilities are included on the start date.
  A 40 payment on December 30 followed by a 40 coupon on January 1 leaves zero closing cash
  from a zero opening, yet requires 40 of funding on December 30, even in one annual bucket.
  Expand **Investigate** for each base-ladder breach to see the first day below reserve,
  the worst known gap and its earliest date, and the first subsequent day at or above reserve.
  An open episode stays below reserve through the horizon. If liquidity becomes unknown
  during a breach, recovery is indeterminate. Neither outcome supplies a recovery date.
  Earlier runs lack daily episodes. A reported bucket close cannot date recovery. A missing
  asset schedule makes the currency ladder incomplete. Retained version 1 runs report only
  bucket-close breaches and keep their original results. Floating coupons projected from curves are shown as forecast receipts. Calls,
  puts and prepayments are not assumed and the contractual ladder does not reinvest receipts. Currencies are never netted or
  converted. An unavailable payment makes every later closing balance unavailable.
- **Reinvestment assumption (optional).** `reinvestment` takes at most one row per currency with
  `currency`, `annualEffectiveRate` (a fraction above −1 and at most 1) and a stated `label`. Each row
  adds a separate hypothetical path beside the contractual ladder: positive end-of-day balances grow at
  the declared rate over ACT/365 days, and deficits are neither funded nor charged. Each bucket shows the
  hypothetical income and closing balance on that path. The currency summary reports total income, the
  path's first shortfall and largest gap, and whether funding *depends on reinvestment*: the contractual
  ladder breaches the reserve and the reinvestment path does not. The "Every interim payment funded"
  check always uses the contractual ladder. The declared rate is an assumption, not an available yield.
  For example, USD 100,000 at a declared 10% for 365 days meets a USD 105,000 payment only through
  USD 10,000 of hypothetical income. Contractually the payment is USD 5,000 short.
- **Funding stresses (optional).** `fundingStresses` takes up to 10 uniquely named rows. Each row
  re-runs only the contractual funding ladder with explicit levers and reports every currency beside
  the unstressed base. The levers are `projectedLiabilityIncreasePercent` (0–1000%, applied only to
  `Projected` flows, such as unexpected withdrawals) and `projectedLiabilityAccelerationDays`, which
  brings projected payments forward but never before the analysis start. `assetReceiptDelayDays` pays
  every asset receipt late; receipts pushed past the horizon leave the ladder and are counted.
  `defaultedSecurityIds` removes every receipt of those holdings with no recovery, and
  `excludeForecastReceipts` removes curve-projected receipts. Removal applies only to positive receipts,
  so payments owed on short holdings stay. The day levers range from 0 to 3660 days.
  A stress that sets no lever, has a duplicate name or is out of range is refused before retention.
  Contractual liability amounts are never scaled. Each row reports closing liquidity and its change
  from the base, the first shortfall date, the largest shortfall and whether the shortfall is *new*:
  the base meets the reserve throughout and the stress does not. That flag is unavailable when either
  ladder is incomplete. Stresses do not reprice either side, apply reinvestment, assume recoveries
  or convert currencies. The base ladder, economic measures and immunization checks are unchanged.
  Open **stress movements** for the scenario and currency to inspect the retained breach, worst gap,
  recovery and signed cash flows. For example, with zero opening cash and reserve, a 40 USD coupon
  on January 1 funds a 40 USD claim on January 5. A ten-day delay leaves a 40 USD gap until January 11
  even though both paths close at zero. The receipt is marked missing at the first breach.
  Select **Compare cash through** to inspect each breach, worst known gap or recovery date.
  Each row subtracts the base signed cash through that day from the stressed signed cash through
  that day, including same-day movements. The delayed coupon changes cash by −40 USD on January 5
  and zero on January 11. An accelerated payment reduces cash until its original due date, when
  only any amount increase remains. The total requires complete base and stress ladders.
  Retained amounts keep their precision, so the change can differ from subtracting rounded closes.
  This change excludes opening cash and does not measure the reserve deficit.
  Asset references use the original zero-based position and flow indices within the run plus security ID.
  Removed receipts have no stressed date. A dated payment with an unavailable amount remains unknown.
  Changed payments outside the horizon explain counts only. Older summaries without movements cannot
  identify displaced flows. Reopening uses saved evidence and authorizes no trades or postings.
  Results carry `alm-funding-stress-v1`. For example, Fixture A with receipts 10 days late keeps
  the USD 20,000 closing balance. Its worst gap deepens from USD 20,000 to USD 60,000.
- **Funding headroom and tolerances.** A stress tests a value you guess. This block (`alm-funding-resilience-v1`)
  finds the value at which each complete contractual ladder breaks:

  | Limit | Meaning |
  |---|---|
  | Lowest cash above reserve | Smallest day-end liquidity above the reserve, and the day it occurs. It is the settled cash that could leave on the analysis start without a breach within the horizon. Negative means the cash that must be added. |
  | All receipts can be late by | Most whole days that every positive receipt can be late together |
  | Projected payments can rise by | Largest uniform increase of `Projected` payments; contractual payments are never scaled |
  | Loss that can be absorbed, per holding | Largest share of that holding's receipts that can be lost, with no recovery, and the shortfall if all are lost |

  Each limit has the meaning of the matching stress lever and changes one input alone, so limits cannot be
  combined. Amounts and percentages round down. A ladder that is already short reports no tolerance, and an incomplete
  ladder reports nothing. Forecast receipts count and are disclosed. Payments after the horizon are not
  covered, so free cash may still be needed for them. The limits are not probabilities or forecasts.

  For example, cash is 100 with a reserve of 20. Bond A pays 60 on day 10 and bond B pays 70 on day 20. A
  contractual 100 is due on day 25 and a projected 50 on day 40. Liquidity after the last payment is 80, so
  headroom is 60. Receipts can be 15 days late, and the projected payment can rise by 120%. Losing A leaves exactly the
  reserve. Losing B leaves 10 too little, so funding depends on B.
- **Economic valuation.** Liabilities are discounted only on an explicitly selected basis: a retained
  Discount curve version (rejected when recorded after the knowledge cutoff or dated after the
  analysis start) or a stated flat annual-effective rate with currency and label. A profile in several
  currencies needs one basis per currency: `liabilityDiscount` names the first and
  `additionalLiabilityDiscounts` up to 10 more. Two bases for one currency are refused, and a currency without
  a basis stays unavailable. Asset yields are never substituted. Asset value, DV01 and scenarios come from the shared bond risk model.
- **Surplus and sensitivity.** Surplus, funding ratio, DV01, effective duration, leverage-adjusted
  duration gap and a first-order surplus change (labelled an approximation) per currency. Parallel
  up/down and steepening rows are full revaluations of both sides with the bond model's continuously
  compounded zero-rate shift. These are economic measures, not book values, recognized liabilities,
  statutory surplus or regulatory capital.
- **Settled cash.** Surplus and funding ratio count bonds only. When one sourced opening-cash row exists
  for the currency, *surplus including cash* and *funding ratio including cash* add it at face value, and
  nonzero cash adds a second coverage check. For example, bonds of 30 and cash of 90 against liabilities worth
  100 show a bond-only surplus of −70 and a surplus including cash of 20. A missing row leaves these
  measures unavailable. Rate scenarios and duration measures stay bond-only.
- **Convexity.** Asset and liability effective convexity come from the full parallel up and down
  revaluations. The *symmetric-shock surplus change* adds the surplus changes of both shocks: first-order
  effects cancel, so a negative amount means the liabilities are more convex and a large move in
  either direction costs surplus. The matching check supports immunization only together with a
  dollar-duration match. It is not option-adjusted.
- **Asset spread widening (optional).** `assetSpreadWideningBps` (above 0, at most 1000) reprices every
  holding with a wider calibrated credit spread and leaves the liability basis unchanged. It shows
  spread risk that duration and key-rate matching do not cover. A holding without a uniquely calibrated
  quote spread leaves the scenario unavailable. If the liability basis itself carries credit
  spread, the scenario overstates the surplus loss.
- **Key-rate DV01 profile.** `keyRateTenorsYears` names up to 10 distinct whole-year vertices from the
  analysis start (default 1, 2, 5, 10, 20 and 30; an empty list skips the profile). Each vertex is bumped
  ±1bp with a triangular shape that falls to zero at the neighbouring vertices and stays flat beyond the
  outer ones, so the bumps add up to a parallel shift. Liabilities are repriced on the selected discount
  basis. Each curve-discounted holding is fully repriced by the shared bond model with the same retained
  calculation request as its baseline. Vertex DV01s therefore sum approximately to the parallel DV01.
  Net is assets minus liabilities; a positive net loses surplus when that rate rises. A holding priced on
  its own yield, or one whose repricing is blocked, leaves that vertex unavailable rather than zero.
  A parallel DV01 match can hide offsetting vertex exposures, for example a 2- and 30-year barbell against
  a 10-year bullet liability.
- **Immunization checks.** Present-value coverage (bonds alone, and including settled cash), dollar-duration
  match within a tolerance, asset convexity at least covering liability convexity, key-rate
  match (every vertex's net DV01 within the same tolerance of the total liability DV01), surplus
  under each scenario, every interim payment funded, no embedded asset optionality and contractual
  liability amounts. Meeting every check does not eliminate credit, reinvestment, liquidity, basis or
  assumption risk.

Each run is retained under its run ID with its request; retrying the same inputs returns the retained
result and different inputs under the same ID are refused. Revise a liability projection as a new run:
earlier runs keep their original projection. The comparison route reports which inputs changed
(holdings, profile, discount basis, economic date) and per-currency measure differences, including funding
headroom. Runs retained before headroom was calculated show it as unavailable.

**Why the surplus changed.** Open the earlier run and compare it with the later one. For each currency the
comparison splits the surplus change into effects that sum exactly to it (`alm-surplus-attribution-v1`):

| Effect | Meaning |
|---|---|
| Holdings bought, sold or matured | Changed face at the earlier value per face; new holdings at their later value |
| Revaluation of holdings kept | Price, curve, carry, coupons paid out and model changes together |
| Settled cash | Change in the supplied opening cash; left out unless both runs have it |
| Liabilities that fell due | Earlier flows due by the later start and absent from the later profile; confirm they were paid |
| Revised liability flows | Added, removed, re-dated or re-estimated flows on the earlier discount basis |
| Passage of time on liabilities | Discount unwinding to the later start on the earlier basis |
| Liability discount basis | Replacing the earlier basis with the later one |

Liability effects are applied in that order, and another order would split the same total differently. The
calculation uses retained values and the earlier run's exact retained curve version; it reprices no holding.
It is unavailable, with a reason, when the first run starts later than the second, a holding or flow has
no value, the curve version is missing or altered, or it does not cover a later payment. Coupons and
maturities lower asset value and appear as cash only if the later run's opening cash includes them.

Nothing in this workflow trades, transfers cash, posts journals or changes
mandates or limits.

### Import liabilities from CSV and check for duplicates

**Retained liability totals** compares undiscounted payments with each base ladder period.
The check rounds each period sum once to currency precision, with midpoints away from zero.
Displayed source subtotals keep their precision. Expand the counts to see contractual and projected amounts by currency through the horizon
(inclusive) and after it. The first period includes overdue payments. Missing amounts stay
separate from known subtotals. Investigate period or later-count differences before using the
ladder. Older numeric values without exact decimal text can make the check unavailable.
Reopening uses the saved result, independent of the current editor. **Last CSV import totals**
describes the last accepted file before edits. Compare both views with the original source.
Neither detects omissions common to both records or establishes funding adequacy.

**Import liabilities from CSV** (inside the asset-liability analysis) fills the liability profile from a file.
State the profile ID, name, version, source and any assumptions; the panel offers a template.

| Column | Rule |
|---|---|
| `paymentDate` | Required, `YYYY-MM-DD` only |
| `amount` | Required column, positive, such as `1250.50` or `1,250.50`. Blank means unavailable, not zero |
| `basis` | Required, `Contractual` or `Projected`. Projected rows need a stated assumption |
| `currency` | ISO code in capitals. Leave the column out only when you state one currency for the file |
| `flowId`, `category`, `note` | Optional. A missing ID becomes `row-N` |

The file must be UTF-8, comma-separated and at most 5,000 payments. Unknown columns and values that could be
read two ways, such as `31/01/2027` or `35,00`, are refused. Any error refuses the whole file and lists the rows.
Rows with the same date, currency, amount and category are reported as possible repeats.

The import and every opened analysis compare the liabilities with two kinds of record
(`alm-financing-check-v1`):

| Record | Likely | Possible |
|---|---|---|
| Outstanding expected payments in this account's retained cash forecasts | Same currency, date and amount | Same amount within five days, rows that add up to the payment on its date, or a liability without an amount on that date |
| Active or scheduled intercompany loans borrowed by the account's legal entity | Never: agreements record no payment amount | Same currency on a scheduled payment or end date, or a liability that names the agreement code |

A match is a prompt to review. The analysis counts only the profile, so keep the payment there once. A loan
belongs to the legal entity, so it may relate to another of its accounts. A source that is not configured, cannot
be read or lacks a legal entity is shown as not checked, which never means there are no duplicates.
Direct-lending loans are assets and are not compared. The check uses the records you can access at that moment.
It is not saved with the run, and it changes no liability, record or result.

### Find dedicated funding for a liability shortfall

**Dedicated funding proposal** (below the asset-liability analysis) answers: *how much new money, invested
in which Security Master bonds at the analysis start, would meet every payment in one currency on its
date while keeping the reserve?* The methodology is `alm-dedication-v1`, routed at
`POST /api/ledger/books/{book}/accounts/{account}/asset-liability-dedication`, with `GET` on the same
route for retained proposals and `GET …/asset-liability-dedication/{runId}` for one retained request
and result.

- **Inputs.** The same liability profile shape as the analysis, the `currency` to fund, settled opening
  cash rows (one per currency, optional `minimumReserve`), up to 200 `candidates` (`securityId`, an
  optional stated `cleanPricePer100` and an optional `maxFace`), the horizon end, whether to count
  receipts from accepted holdings (`includeExistingHoldings`, default true), and optional hard limits:
  `maxNewMoney` (the funding actually available), `maxPurchaseCost`, `maxIssuerCostShare` and
  `maxSecurityCostShare` (fractions of total purchase cost) and `lotFace` (whole lots). New money that
  is not invested is held as cash. Without `maxNewMoney`, every shortfall can therefore be funded, and
  the other limits change the purchase mix rather than feasibility.
- **Current ledger.** Opening cash plus existing receipts minus liability payments, end of day.
  Deficits are carried rather than floored, so a later receipt cannot hide an earlier shortfall. For
  example, 10,000 opening, January +20,000/−50,000 and February +80,000/−40,000 closes January at
  −20,000 and February at +20,000; the January shortfall is reported.
- **Candidate eligibility.** Each candidate is priced and scheduled by the shared bond model per 100
  face (`TotalCash`, including accrued interest and fees). A candidate is excluded, with its reason
  shown, when it is in another currency, has embedded exercise rights, relies on projected floating
  receipts, has no price, pays nothing by the last liability, or (with an issuer limit) has no known
  issuer.
- **Solve.** The governed HiGHS cash-flow matching model buys at the analysis start from opening cash
  plus new money and minimizes new money, then purchase cost. Existing receipts are committed flows.
  Every timeline date must close at or above the reserve. Surplus earns nothing. Receipts after the
  last liability are not credited. Each published proposal is re-verified as a decimal cash ledger.
- **Outcomes.** `Proposed` (minimum new money, purchases, cost shares and the ledger with the proposal),
  `AlreadyFunded` (nothing to buy), `Infeasible` and `Unavailable`. An unavailable liability amount, a
  missing opening-cash row, an incomplete holdings population or an unresolved existing schedule makes
  the proposal `Unavailable`; none is treated as zero. When limits conflict, the result is `Infeasible`
  and nothing is proposed. Diagnostic re-solves report the unconstrained minimum new money and name
  whether the cost ceiling or the concentration limits block funding. Their purchases are never
  reported. When no candidate is eligible, the proposal is the largest current shortfall in new money
  held as cash.
- **Not modeled.** Currency conversion, credit default or downgrade, market impact, bid-offer and
  liquidity of the proposed bonds, and reinvestment income.

Proposals are retained under their run ID like analyses. A different request under a retained ID is
refused. A proposal is analytical: it creates no order, holding, journal, transfer or mandate change.

### Test portfolio alternatives before deciding

**Test portfolio alternatives** (below the dedicated funding proposal) answers: *if I made these trades, or
this bond were called, which liability measures would improve and which would worsen?* It starts from one
retained asset-liability run, so the liabilities, discount basis, dates and stated assumptions stay the same.
The methodology is `alm-alternatives-v3`, routed at
`POST /api/ledger/books/{book}/accounts/{account}/asset-liability-alternatives`, with `GET` on the same route
for retained evaluations and `GET …/asset-liability-alternatives/{runId}` for one request and result.

- **Inputs.** `baseRunId` and 1 to 10 uniquely named `alternatives`. Each holds `trades`
  (`securityId`, signed `faceChange`, stated `cleanPricePer100`, optional `transactionCost`), optional
  `contributions` of new money (`currency`, `amount`, `source`) and optional `exercises` (`securityId`,
  `kind` `Call` or `Put`, `exerciseDate`). Alternatives are independent of each other.
- **Base check.** The base run must reproduce exactly from its retained inputs. A run from an earlier
  methodology, or one whose curve version is gone, is refused; run the analysis again.
- **Trades.** They settle on the analysis start at the stated nominal clean price per 100 of current face plus
  modeled accrued interest, and change that currency's opening cash. For an inflation-linked bond enter the
  index-adjusted price, not the real quote. A holding with unresolved terms or receipts cannot be traded. A resized holding keeps its retained value per face. A new bond is
  valued by the shared bond model from the stated price. Selling below retained value lowers surplus by the
  difference and the cost. A sale cannot exceed the holding, and a short holding can only be reduced.
- **Cash.** A purchase beyond available cash shows as a shortfall on the analysis start; it is not financed.
  A trade in a currency without exactly one opening row is unavailable, never converted.
- **Assumed calls and puts.** The date must be declared in the terms and coincide with an unadjusted coupon period end. Remaining
  principal is received at the declared price and later interest is lost. The redemption appears under
  forecast receipts because the exercise is not confirmed. Only funding is evaluated: economic value, surplus
  and rate exposure are unavailable. Floating, inflation-linked and mid-coupon exercises are refused, including
  a call moved off its coupon date by a business-day calendar. Version 3 reruns the same funding stresses on each changed portfolio. Compare each scenario with its stressed base by currency. Check the notes for an unaffected scenario, for example a default on a sold security. Earlier evaluations have no stress comparison. Reopen the original result for history or evaluate again for new evidence.
- **Read the stress comparison.** Check the assumptions and currency first. The first shortfall compares
  end-of-day reserve breaches in calendar days. Closing change subtracts the stressed base close from the
  stressed alternative close in that currency. With receipts delayed ten days, selling 100 face at par
  can raise cash from 460 to 560 before a payment of 500. This avoids a shortfall of 40 even though
  forgone coupons reduce the horizon close from 1,060 to 1,050 (change -10). Identical breach dates
  can hide different peak needs. Incomplete pairs show no derived comparison.
- **Results.** For each currency: the largest shortfall, funding headroom (since `alm-alternatives-v2`), surplus
  including cash, net DV01 and the largest net key-rate DV01, each marked improved, unchanged, worsened or unavailable. Immunization checks that change
  status are listed. Measures are not weighted or scored, and no alternative is recommended.
- **From a proposal.** The panel can add a retained dedicated funding proposal's purchases and new money, if
  it was solved for the same start date and liability profile and stated a price for each purchase. The base run's
  own cash, reserve and holdings still apply. Proposals round accrued interest per 100 face and evaluations round
  it on the full face, so a minimum-funding proposal can show a small residual shortfall.

For example, an account holds 1,000 face of a two-year 5% bond and 500 of cash. It owes 500 in one year and
1,000 in four. Selling the bond and buying 1,200 of a four-year 4% bond, both at 100, brings net DV01 closer to
zero. It also leaves 300 + 48 − 500 = −152 after the first payment, where the base run had no shortfall.

Evaluations are retained like analyses and never change the base run. They are hypothetical: they create no
order, holding, journal, transfer or mandate change. Price, credit, tax, concentration and mandate eligibility
need separate review.

## Adopt US GAAP income and coupon policies

Adopt these separately on an owned US GAAP amortized-cost book. Example governed `RulesJson` sections:

```json
{
  "bondIncome": {
    "modelVersion": "bond-income-us-gaap-v1",
    "accrualPolicyVersion": "bond-income-accrual-v2",
    "floaterPolicy": "AcquisitionIndex",
    "capitalizeEligibleDirectCosts": true,
    "recognizeObservedIndexation": true,
    "amortizeQualifyingCallablePremium": true
  },
  "bondCouponRecognition": {
    "modelVersion": "bond-coupon-recognition-v1",
    "accounts": {
      "receivable": "Assets/InterestReceivable",
      "payable": "Liabilities/InterestPayable",
      "income": "Revenue/BondInterest",
      "cash": "Assets/Cash",
      "tax": "Expenses/WithholdingTax",
      "fees": "Expenses/CustodianFees"
    }
  }
}
```

Paths are illustrative: resolve distinct actual ledger accounts. Receivable/cash require assets,
payable liability, income revenue, fees expense and tax an eligible asset/expense account.

Retain reviewed clean acquisition consideration, purchased accrued interest, acquisition index/FX and
each fee's source/treatment. Eligible direct acquisition costs enter clean basis exactly once only
when capitalization is elected. Expense and tax items do not become amortizable cost. Premium
amortization, discount accretion and observed indexation remain distinct; principal is not disposal
income. Floating policy explicitly chooses `AcquisitionIndex` or `ProspectiveReset`. Qualifying
callable-premium treatment uses supported preset calls for amortization, not actual exercise/cash.

The explicit `bond-income-accrual-v2` subpolicy is captured in the retained acquisition facts as
well as the book policy. It separates active-period accrual from earlier fully earned, unpaid
coupons, so a payment lag cannot subtract the same coupon twice from clean carrying value.
Receivables and payables retain their separate signed obligations. Native payment rounding is
recognized at the obligation boundary, with any rounding adjustment retained separately from
active-period income. Purchased opening interest remains an evidenced acquisition balance.
Omitting the subpolicy preserves legacy arithmetic; new legacy-policy preparation in an unsafe
overlapping payment-lag window requires policy review. Changing a book setting does not rewrite
an existing lot's acquisition election, prior receipts or reversal authority.
An acquisition that also transfers earlier fully earned, unpaid coupons requires reviewed opening
entitlement allocation; a net purchased-interest total cannot establish separate gross rights.
Advance payment before an accrual period ends remains a booked-income coverage gap. Available
market valuation and cash forecasts remain usable. A v2 frozen income schedule can reach the
declared final payment date, including its retained calendar adjustment; later dates are not guessed.

Completed coupons round once at the security/account obligation's native currency boundary, then
allocate the rounded amount across authoritative entitled lots by residual fractions and stable lot
identity. Saved allocations retain lot versions, dated entitlement inputs and acquisition settlement;
individual lots do not independently round the same holder obligation. Gross, net, tax and fee shares
cannot exceed the retained full allocation, including when several lots share one bank receipt.

Raw modeled income retains twelve-decimal calculation economics and the retained projection inputs.
Noncash carrying and coupon-accrual targets use cumulative `bond-booked-target-10dp-v1` rounding
(ToEven, ten decimals) to match journal storage. Instructions retain raw, booked and residual amounts.
Native payment cash uses the currency minor units, including JPY zero and KWD three decimals.
Opening facts and adopted acquisition legs must already fit journal precision; otherwise a reviewed
opening correction is required. This policy never creates acquisition rounding income.

The income model supports performing long face lots and monthly, quarterly, semiannual or annual
schedules, plus at-maturity zero-coupon accretion using annual effective yield. Unsupported historical entitlement/partial-relief cases refuse rather than applying
today's quantities to past periods. Signed earned balances become receivables or payables. Cash
clearing verifies signed gross/net amounts, deductions and prior consumption, and cannot clear more
than outstanding earned/purchased interest.

First recognition also proves the canonical acquisition journal and its exact account/security/lot
history. Purchased seller accrued interest must already be booked separately. Prior manual coupon
entries, unscoped history or ambiguous legacy opening balances block recognition or clearing;
missing history is not a zero recognized balance. Each later posting also verifies the retained
native receipt chain and current book history. Exact canonical noncash amortization remains separate.
Resolve ambiguous coupon accounting through retained reconciliation before continuing.

Before final scheduled principal closes a lot, reconcile its final earned coupon target. Principal
may settle while coupon cash remains unpaid: the closing instruction pins the actual earned receipt,
journal and frozen native entitlement. Fully earned, observed coupons paid later retain their real
payment dates and holder allocations at principal payoff; unfixed or unearned rights block closure.
Later coupon cash and typed reversals use that frozen authority and the actual closed-lot mutation,
without reopening principal or recognizing new income. Exactly zero earned income with a wholly
purchased coupon uses the actual acquisition journal and separately booked purchased receivable or
payable as its anchor, without an artificial zero journal. This bounded separation supports one
fully purchased coupon and nonaccreting par principal; nonpar, mixed or unmatched tails refuse.
Single-period signed accounting yields retain an affine recurrence certificate and positive
accumulation/residual checks; this accounting allocation certificate does not alter contractual
cash dates or certify a market cash IRR. Existing holders accrue their retained contractual coupon
through an ex-coupon window; purchaser invoice accrued interest remains a separate settlement input.

Governed carrying-income preparation currently requires the acquisition and functional currencies
to match. Coupon recognition also requires acquisition/projection currency to match the book's base
currency. A historical acquisition FX rate does not establish today's functional income or coupon
translation. Foreign native previews and cash planning remain available within their coverage; booked
FX recognition needs a separately adopted dated translation policy.

Preview with account/book/lot/period IDs and an elapsed recognition date; review the fingerprint and
prepare that exact fingerprint. Coupon preparation retains a canonical event-spine projection.
Ordinary review, open-period controls, evidence checks and atomic journal/lot posting remain required.
Changed recognized economics use explicit receipt reversal/rebook. Supply the exact posted
`reversesReceiptId`, a `correctionRationale` and no new cash allocations in an authorized open period.
Unwind later recognition on the affected lot first. The retained inverse releases only that receipt's
net/gross/tax/fee shares and preserves other lots' claims; prepare a fresh reviewed rebook afterward.
Generic journal reversal cannot bypass typed coupon state restoration. Commands neither self-approve nor execute payments.
The performance accounting bridge covers governed selected-lot calculations and checks closing-face
coverage; it never adds amortization/indexation again to market return.

## Verification, recovery and activation

Exercise synthetic missing-fixing, signed-coupon, partial-payment, deduction, revised-source,
missing-FX and conflicting-statement cases first. Consult actual test/PR records for results; this
procedure does not assert that local, PostgreSQL, browser or hosted checks passed. Live-provider
behavior retains its separate evidence label.

Back up the configured data root and database before adopting migrations or policy. Retain accepted
custodian revisions, market observations, curve versions/policy, saved runs, monitoring/casework,
provider responses, performance sources and coupon receipts. Missing/corrupt evidence blocks; it is not zero holdings or
income. Correct through retained revision/review workflows rather than deleting receipts/journals.
Deployment performs no customer cutover, posting, exercise, funds transfer or live execution. Legacy
analytics, ladder, amortization and journal dispatch/payloads remain preserved. Follow the repository's
financial-change verification and the owner's merge/activation decisions; synthetic development
evidence is not production certification.

Legacy floating-v3 observed-fixing receipt pins remain replayable through floating-v3 analytics.
The new workflow explicitly refuses those receipt pins and uses retained typed bond-market inputs;
no selected receipt silently becomes a latest observation.

## Review execution costs for a session

With trade-view permission for the session, request
`GET /api/execution/sessions/{sessionId}/tca`. For fills recorded as face
value at a percentage of par, total notional is clean principal. A sale of
10,000 face at 98.5 contributes 9,850 to sell notional. The symbol's average
sell price stays in quote units (98.5). A commission of 9.85 is 10 basis
points of clean principal. Review accrued interest, settlement cash and posted
fees using the financial records for the trade.

Compare `executionQuality.benchmarkedFillCount` with `costSummary.totalFills`
before interpreting average limit-price improvement. Each included fill uses
its reported limit when terms are explicit, otherwise the latest available
order snapshot at the fill timestamp. Market fills and fills lacking a usable
limit are excluded from the average. A count of zero means the reported
average carries no benchmark evidence.

At both session and symbol level, compare `commissionCoverage.reportedFills`
with `totalFills`. The coverage rate divides signed reported commission by
the principal of those same fills. An explicit zero fee contributes its
principal, a rebate reduces the numerator, and an absent fee contributes
neither. If no fee is reported there is no covered rate. The older
`commissionRateBps` still divides reported fees by principal across all
fills. Only fills with reported fees participate in the outlier median.
Before comparing rates across sessions, verify the fee and principal currency
and inspect how much notional each rate covers.

## Position valuation and accounting explanation

For a retained positive fixed-rate bullet position, use the asset financial summary or WPF Security Passport to calculate, save and reopen clean/accrued/dirty market values and a compatible posted carrying comparison. Read [the supported scope, independent fixture and recovery procedure](bond-position-valuation.md).
