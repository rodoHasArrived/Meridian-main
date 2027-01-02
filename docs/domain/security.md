# Security

**Status:** active guidance  
**Owner:** core-team  
**Reviewed:** 2026-12-24

## Definition

A Security represents a financial instrument, investable asset, or fund interest that can appear in positions, transactions, valuations, reconciliations, and reports.

## Relationships

- Belongs to or references an issuer, obligor, counterparty, or fund sponsor when applicable.
- Can have positions across multiple portfolios.
- Can be referenced by transactions, prices, corporate actions, expected cash flows, and reconciliation evidence.
- Can flow into accounting events when valuation, income, realized gain/loss, or capital allocation rules require it.

## Business Rules

- A Security must have stable identity separate from provider-specific symbols.
- Provider symbols, CUSIPs, ISINs, tickers, and local IDs are identifiers for matching, not the canonical security itself.
- Per-security ledger accounts (holdings, short payables, dividend and interest receivables) are keyed by SecurityId; the ticker is a display attribute, so a ticker rename keeps one account history (decision 2026-11-25).
- Identity-only bulk onboarding requires the source to supply the instrument currency. Existing revisions retain their recorded currency until an authorized correction.
- Security type drives required attributes, valuation rules, and reporting treatment.
- Security master changes that affect accounting or reconciliation require retained evidence and review state.

## Examples

- Public equity share
- Bond
- Private loan
- Derivative contract
- Fund interest

## Future Expansion Notes

Future additions should support richer issuer hierarchies, multi-identifier matching, corporate actions, expected cash-flow models, private-asset attributes, and fund-interest look-through behavior without coupling provider ingestion directly to accounting records.

## Price and projected-cash-flow evidence

A raw price observation has security, source, effective timestamp, recorded timestamp and explicit
quote units. Golden-copy selection uses both economic and knowledge cutoffs with a retained
hierarchy version. An untyped legacy quote or an assumed class-level par value is insufficient
valuation evidence.

A price can also state its `quoteCurrency` (Security Master migration 084). `GBX` is pence and is kept
as pence, never as `GBP`. When a price is valued, a stated currency that differs from the security's is
refused with `PriceCurrencyMismatch`. The one exact conversion is pence on a GBP security, at 100 GBX to
1 GBP, so 250 GBX values at 2.50 and the result says `MinorUnitConverted`. A currency-per-unit price
that states no currency is read in the security's currency, as before, and says `QuoteCurrencyUnstated`.
Prices in different currencies are not compared, except pence and pounds of a GBP security, which are exact.

A close-price line keeps the security's currency, and its selected price must be in it: another currency is
blocked with `PriceCurrencyMismatch`. Pence on a GBP security is blocked with `MinorUnitPrice`, because a close
price is not converted; on a security held in `GBX` pence is its own currency and can be closed. A source that
states no currency is compared as the security's currency and is shown as unstated. Snapshots retained before
the currency was captured keep the rules they were assessed with.

A quoted value of an option or warrant is contracts times the contract multiplier times the quote, and of a
commodity lots times `contractSize` times the quote. A missing multiplier or size is refused (`ContractMultiplierUnavailable`). A future is refused
(`MarginedContractNotValued`): its gains and losses are paid daily as variation margin, so its notional
is not its market value. The daily mark multiplies quantity by price, so it marks only lots counted in shares
or units and quoted per unit. It refuses, with a reason, percent-of-par and contract classes, balances (repo,
deposit), notionals (swaps, swaptions, caps and floors, credit default swaps), currency amounts (FX, cash
sweeps), commitments and CFDs; structured notes keep their own conversion. A commodity is refused unless
its record states a `contractSize` of 1: held and quoted per unit, it is marked. Any other size, or none
recorded, is refused rather than valued as if one lot were one unit.

Data providers mark minor units with a lower-case last letter. `ProviderCurrencyCodes` reads the case
before folding it: `GBp` becomes `GBX`, and a minor unit without an accepted code (`ZAr`, `ILA`) is
refused with a reason. This covers the currency a declarative connector declares for its bars, dividends or
fixings, a historical source requirement, and every Security Master create, import and common-terms
amendment, where a `GBp` listing is recorded as `GBX`. Amounts are kept as the provider sent them. A dividend in pence does not match a
GBP accounting scope, so it is reported instead of accrued.

Files and statements state one currency for several amounts in a row (price, cost, value, cash). When
that currency is a minor unit, nothing proves which amounts are in it, so the row is refused with the
reason and never converted. This covers holdings, account-activity and lot files, onboarding opening
balances, trial-balance and journal files, bank feeds, every statement connector, and the bank lines, balance
snapshots and margin snapshots recorded on an account. In a provider integration mapping only
`security.currency` of security reference data keeps pence, as `GBX`. Broker portfolio
adapters keep the unit as a label (`GBX`, or the stated `ZAr`), and a portfolio stated in a minor unit
is not captured. A command that reaches the security domain still stating `GBp` or `ZAr` is refused with
`currency_minor_unit`. Stored events are not checked, so they replay to the currency they always had.

A dividend belongs to the holder when the ex-date begins to trade on the listing market. Automated accrual
reads the latest position snapshot before that instant: 04:00 New York for US listings, 07:00 local time for
the other supported markets (`ListingMarketDay`). An evening sync in New York therefore counts although its
UTC date is the ex-date, and a Tokyo ex-date begins on the UTC day before. The market is
`primaryListingMic`, the `exchange` label, or the one market the listing identifiers name. If none is
recorded, or its hours are not known, the last snapshot of the UTC day before is used, provided every
snapshot that could precede the opening agrees: those between 21:00Z that day and 15:00Z on the ex-date, and
the last one before 21:00Z when the decision falls after it. If the quantities differ, that dividend is
reported as a blocker that asks for the listing market; it is never recorded as "no draft required".
The first later snapshot is checked too. The quantity must be confirmed when that snapshot was taken before
the market's regular open and shows a larger position, or any change after a last snapshot from before the
previous close; and when it shows a new long or short position after such an early snapshot. The change may
then have been traded before the ex-date.
Snapshot age counts back from the last weekday, so a Friday snapshot serves a Monday ex-date. Shares sold on
the ex-date still accrue; shares bought on it do not. A zero position is recorded as a note and does not
block the schedule. An account that is short owes the dividend to its lender, so the schedule keeps the month
open and names the amount until the [payment in lieu](short-carry-charges.md#short-positions-over-an-ex-date)
is recorded or acknowledged. Dividends of 25% or more and due bills follow other rules and need the reviewed
workflow.

A rate scenario moves only coupons that are not yet known. A floating-leg period that has already reset
keeps its fixing in every scenario. A swap leg does not record when its current rate was set, so that rate is
taken as the running period's fixing; add a reset schedule when it is not. A scenario receipt retained before this rule replays the number it
recorded.

A deliverable FX forward's contractual cash-flow preview shows its two undiscounted payments on the
value date, each row in its own currency and never netted. See
[contractual cash-flow projection](contractual-cash-flow-projection.md#fx-forward-payments).

An absent coupon or fixing is unresolved economics, distinct from contractual zero. A normalized
per-100 schedule is analysis only until actual principal/notional is retained. Bills and discount
commercial paper pay principal rather than coupon interest; carrying-value accretion is separate.

The legacy multi-leg projection carries amounts without a currency, so it refuses legs in different
currencies with the typed blocker `MixedCurrencyLegs` instead of netting them: no net schedule and
no per-leg schedules are produced, and nothing posts. A leg that declares no currency is read in
the security's currency; no FX conversion is inferred. A calculation receipt retained before this
refusal existed still replays the calculation it captured.

Price-selection receipts retain an immutable result, hierarchy and comparison snapshot under
security/account identity. Replay by receipt preserves what was actually evaluated even when a
transaction with an earlier recorded timestamp commits later. Timestamp cutoffs alone are
eligibility predicates, not durable certification or a commit-consistent snapshot.

Bond quotation evidence also declares clean/dirty basis, per-100 or currency-per-unit convention,
bid/ask/evaluated status and settlement facts. Analytics can consume an immutable retained receipt
instead of a manually copied price; incompatible, stale or incomplete evidence blocks calculation.
Imported holdings retain original face, factor, accrued interest and consideration basis alongside
provider value, normalized value and variance. Import identity preview resolves every supplied
identifier and retains an operator's conflict decision against the exact matching evidence.

`GetRecordedByIdentifierAsOfAsync` applies that same timestamp limitation to retained Security
Master event state and alias revisions. Its recorded cutoff filters stored timestamps; the separate
effective cutoff selects identifier validity. Event timestamps and alias transaction timestamps can
precede lock acquisition and commit. A later commit can therefore change a repeated query with the
same cutoffs. Imported alias baselines also have a migration availability eligibility boundary;
earlier alias contents remain unknown. This identifier API retains no evaluation receipt and makes
no claim about which transactions were visible at a historical cutoff.

## Asset detail terms and market comparison

Full term reads expose one canonical stream version, its economic window, a content fingerprint,
matching source metadata and the exact original term JSON. The fingerprint identifies read inputs;
it is not a retained transaction-visibility receipt or edit authority. Schema metadata does not
replace unknown, nested or read-ahead properties. Explicit zero/false, missing, null, invalid and
ambiguous values remain distinct. Undeclared rate/price/currency units are never inferred. Shared
schema, envelope-version and dated-schedule rules still define compatibility.

Market comparison reads bind an owned book, financial account, security, position, date and
retained economic-state ID/version. The server resolves economic operands and registered models;
a client cannot submit quantities or prices as authoritative values. Security terms are read from
retained dated evidence and checked against their economic window. Golden-copy price receipts are
replayed in their account scope; stale, missing or contradictory evidence blocks amounts.

The supported unit/share holder adapter uses explicit currency-per-unit quotes without a contract
multiplier, and applies the same quote-currency rule as above. Original-face DCF uses the existing factor/cash-flow kernel once and reports dirty
market value; it withholds comparison without a declared compatible carrying/accrual basis.
Contract, notional, currency-amount, commitment, short and liability conventions require their
proven dedicated adapters. No FX translation is inferred. The displayed unrealized comparison is
market value minus retained carrying amount, not realized, total-return or tax-cost P/L, and
retained position projections do not establish posted ledger balances. A `KnownAt` assertion is
refused because this projection does not certify historical transaction visibility.

## Governed edit concurrency

PostgreSQL-backed workbench edits use a durable per-security generation, separate from the canonical
economic event-stream version. Migration `036_security_master_workbench_generations.sql` creates
that fence even when no overlay exists. A command reads the generation, advances it with a conditional
update, validates against the current overlay, and commits the overlay and draft together. A concurrent
command that read the predecessor generation gets a conflict; there is no automatic retry of stale
validation or review assumptions. Reload and explicitly retry so validation runs against the winner.
The canonical stream version is still checked under its existing stream lock before overlay mutation.

Approval scans and decisions, guarded generic patches, submission, discard, and the final
approval-to-published transition use the same database boundary. Revision-store calls outside the
workbench also participate. The stores must share one configured database and schema; mixed durable
and in-memory participants are rejected. PostgreSQL instances do not rely on the process-local gate.
A failed draft insert or cancellation rolls back values, review audit, draft and generation together.
Standalone edit provenance remains best-effort after commit; provenance written during discard joins
the transaction. Optional discard provenance and decision convergence run behind savepoints: a caught
SQL error rolls back only the optional step, leaving the core rejection and overlay change committable.
Savepoint-management failures propagate and roll back the command. The generation fence uses the
same unquoted-schema case folding as the migration runner. Parallel read-model composition serializes
commands on the enlisted connection.

This does not make approval workflow persistence or downstream publish handlers part of a distributed
transaction. Their existing reconciliation and idempotent retry contracts still apply. It does not
implement payload-family, effective-history or shared-economics changes; dated schedule validation
is described separately below.

Deployment requires human schema/storage review and a coordinated writer rollout: drain old writer
instances, apply migration 036 through the normal migration runner, then start the updated instances.
Mixed old/new writers are not covered, because old binaries do not acquire the generation fence.
The additive table can remain during a binary rollback, but the multi-instance guarantee is then lost.
No production migration or operator acceptance is implied by this change.
Use the [governed edit rollout procedure](../operators/security-master-governed-edit-rollout.md)
to collect the independent review, writer-drain, migration, reconciliation and operator-acceptance
receipts. Missing production evidence stays pending even after merge and successful CI.

`SecurityMasterGovernedConcurrencyPostgresTests` forces two independent services to overlap at the
PostgreSQL lock, then verifies incompatible-date rejection, approval exclusion during patch/draft
creation, SQL-failure rollback, cancellation rollback, concurrent reads and composition guards.
The service-backed GitHub Actions integration lane is the required database proof; skipped local
PostgreSQL tests do not satisfy it.

## Dated economic schedule validation

`SecurityEconomicScheduleParser` is the common boundary for factor history, coupon steps and
contractual principal payments. The cash-flow resolver, schema validation, whole-schedule field
edits, canonical mapping and PostgreSQL projections consume its typed results and diagnostics.
This validates supplied economic rows; it does not change the contractual period-generation
kernel or the versioned call/put and schedule-convention rules.

| Schedule | Accepted row rules | Accepted calculation/projection values |
| --- | --- | --- |
| Factor history | Parseable date, factor in `[0, 1]`, unique dates, non-increasing factors in chronological order | Date-sorted factor points |
| Coupon steps | Parseable date, nonnegative rate, unique dates | Date-sorted coupon steps |
| Principal payments | Parseable date, strictly positive amount, exactly representable same-date total | Same-date amounts summed exactly, then date-sorted |

An absent or JSON-null schedule allows the next source to be considered. An explicit empty array
claims ownership and prevents fallback. A non-null malformed selected declaration also claims
ownership but fails with diagnostics; it never becomes an empty schedule or falls through to lower
authority. Source priority remains `profileFields`, outer asset terms, then common terms. Container
and row aliases are case-insensitive, and valid legacy decimal strings and date/timestamp values
remain readable. The free-text `factorSchedule` field stays an operational evidence reference;
its legacy array form is arithmetic, while `factorScheduleEntries` has first alias priority.

The result distinguishes absent, empty, populated and invalid schedules. Invalid results expose no
partial entries. Stable `SM_SCHEDULE_*` diagnostics identify the selected source, actual member
spelling and original zero-based row index, such as
`assetSpecificTerms.profileFields.factorScheduleEntries[1].factor`. Duplicate factor and step dates
are refused even when values match; input order never selects economic truth. Repeated spellings
of a selected JSON member are also refused before JSONB can discard or reorder them; distinct
aliases keep their documented priority. Required row members are checked on retained reads and
partial submissions of whole schedules alike. A class schema can separately require an explicit
schedule assertion (DirectLoan principal payments); a partial submitted-field update can omit it.

Numeric values must be exactly representable as CLR decimals. Parsing must not round an out-of-range
factor into range or a small negative rate to zero. Insignificant trailing zeros and exactly
representable JSON exponent notation remain valid. Principal aggregation accumulates the complete
same-date total exactly before converting it to a decimal, so row order cannot lose a small payment
or change acceptance. A total outside the decimal range yields `SM_SCHEDULE_SUM_OVERFLOW`; an
in-range total requiring rounding yields `SM_SCHEDULE_SUM_PRECISION`. Both identify the last
contributing source amount and expose no partial schedule.

Calculations and relational child tables use normalized entries. Domain codecs use the same valid
typed rows in their original order, retaining separate same-date principal rows for historical
round trips. Canonical create/read/amend mapping carries selected common-term schedules into the
typed kind, including a common-only schedule amendment, so a later revision does not discard them.
Parsing does not rewrite stored JSON, change version stamps, filter dates relative to
today or reconstruct missing historical terms. Canonical commands retain contextual checks such as
maturity windows and principal totals versus par. Nested swap notional/reset schedules and versioned
call/put entries keep their separate contracts.

PostgreSQL refuses invalid schedules before projection mutation. A failed new write or amendment
does not publish partial children, delete the prior projection, advance its version or move a replay
checkpoint. Migration `058_security_master_schedule_decimal_precision.sql` widens only the factor
and principal child-value columns to unconstrained PostgreSQL `numeric`, so every accepted CLR
`decimal` survives persistence without scale rounding or numeric overflow. Apply it through the
normal migration runner before using the corrected projection writer. It preserves existing stored
values; it does not reconstruct previously rounded projections or change retained event evidence.
Any rebuild from retained source terms remains an explicit operational action. Existing invalid
retained input requires an explicit governed correction before these consumers can use it.

The shared fixture corpus is under `tests/fixtures/security-master/schedule-validation/`.
`SecurityEconomicScheduleValidationTests` compares typed values or code/path diagnostics across
the resolver, schema and relational plan; `SecurityEconomicSchedulePostgresTests` exercises database
round trips and rollback with the same fixtures. Hosted checks and independent Security Master and
cash-flow review remain required before merge. Passing these tests does not establish that accounting
entries were previously incorrect or that operators have accepted a deployment.

## Asset-class operational wiring

The domain `SecurityKind` union, C# asset catalog, schema, codec, validators, relational projections,
lot conventions and pack membership are held in parity by `SecurityAssetClassRegistryCoverageTests`,
`SecurityAssetTermsSchemaRoundTripTests` and `SecurityAssetClassParityGuardTests`.
`SecurityAssetClassOperationalWiringTests` extends that guard through actual readiness rows and aliases.

Readiness definitions, depth targets, profile identities and classification keywords are owned by
`SecurityAssetPackRegistry`. A class covered by more than one built-in pack, claimed or planned, is
listed in `DeclaredSharedCoverage` with its reason; `ValidateAll()` reports any other built-in
overlap. Every catalog class receives a row. A new class without a specialized
operational profile stays `ReviewRequired`, including after provider evidence is retained; adding a
class never silently removes it from readiness. Broad operational vocabulary is scoped to readiness,
while canonical aliases are shared through the asset catalog. MBS, ABS, CLO and CMBS evidence belongs
only to StructuredCredit. Profile metadata, including nested fields, cannot contradict the registered
profile's canonical class. Custom profile documents still require explicit typed-term integration to
produce contractual schedules; a readiness row alone does not supply that integration.

### One answer about each class

`SecurityAssetClassBehavior` states what a class is and does, from the asset-class catalog, for every screen.
A class that borrows a related instrument type for provider routing (a Treasury bill or commercial paper as a
bond) keeps its own required terms: neither needs a coupon. "Produces no cash flows" means Meridian schedules
none for the class; settlement can still move cash.

### Conventions unlike the issuer's others

The quality scan reports a debt security whose day count (`IC001`) or payment frequency (`IC002`) differs from
the issuer's other active securities of the same class, currency and coupon type. It needs at least four
others that state the convention, and at least 80% of them agreeing. The finding is `Info`: the value may be
correct, so it opens no exception case and blocks nothing. The browser shows these findings after a scan.

### Dividends retained as pounds that may be pence

Before `GBp` was kept as `GBX`, a provider's pence dividend could be retained as `GBP`, 100 times too large.
The quality scan lists these as `CA001` (`Warning`) for active London (`XLON`) securities: a GBP dividend
above 20% of the latest retained price that states `GBP` or `GBX`. Without such a price it lists the GBP
dividends that came from a provider, so they can be checked, and skips those entered by hand. Nothing is
changed. Compare the amount with the issuer's announcement and correct it with a reviewed amendment. A large
special dividend can be correct. Recording a price with its currency narrows the list.

### Contract notices

The contract-notice list covers futures first notice, last trade and expiry; option last trade and expiry;
warrant, swaption and guarantee expiry; declared call and put notice deadlines; recorded call and mandatory
put dates; and NDF fixings. It does not cover maturities, coupons, resets, preferred-share calls or dates held
only in documents. Call and put deadlines come from the same reader bond analytics uses. A schedule that
reader refuses is listed as unresolved. A call or put whose last notice day has passed stays listed, marked
`deadlineElapsed`, until the exercise date, even when that date is beyond the requested window. The list records no notice and exercises nothing.

## Structured-credit conventions and strips

A StructuredCredit cash flow or accrual is calculated only from stated terms. Issue date, payment
frequency and day count are stored from terms version 7. When one is absent, projection and accrual refuse
with `StructuredCreditConventionsMissing` and name it. Nothing falls back to annual periods or actual/365.
Record the missing value through the governed field edit, with evidence. The quality scan lists the affected
active records as `SC001` and names each missing term; it never fills one in.

An interest-only strip projects the coupon on the pool's outstanding notional and no principal. A
principal-only strip projects the principal and no interest in any scenario. `structuredCreditKind` decides;
without it, an `IO` or `PO` tranche label does. The projection carries `StripKind`, and a retained receipt
replays the leg it captured. Projection is refused with `StructuredCreditStripUnsupported` for an inverse
interest-only strip, a strip whose leg is not stated, an interest-only strip without a positive coupon, and
a principal-only strip that states one (`SC002` in the quality scan).

Strip projections are analytical. Accruals, accounting events (`SM_STRUCTURED_CREDIT_STRIP_UNSUPPORTED`)
and ledger posting stay refused until the accounting owner decides how a strip's income is recognized.
Retained calculation receipts replay as they were computed. The arithmetic for a record with complete
conventions is unchanged, so the model version is too.

## Terms a write may state

A create or term amendment that names a populated term the class does not store is refused with
`SM_TERM_UNDECLARED`, and the refusal lists the fields. Before this, 26 of 32 classes accepted the write
and dropped the value. The rule covers asset terms, their nested members (`legs.0.spred`) and common
terms, for people and feeds alike. Names are case-sensitive, except swap legs and dated schedules, which
their readers match in any case.

- Accepted: every key and alias the class schema declares, the envelope keys, and the legacy schedule
  spellings the class reads (`couponSteps`, `factorSchedules`).
- A bond's legacy nested `coupon` object is accepted only when it repeats the flat keys.
- A profile envelope is stored verbatim and is governed by its approved profile, so it is not checked here.
- An amendment built from the stored document may resubmit an undeclared key that document already carries,
  unchanged. It is dropped, as before, and named in the log.

A Fixed or InflationLinked bond must state `couponRate`, `0` included, or the write is refused with
`SM_BOND_COUPON_REQUIRED`. ZeroCoupon, Floating and Step bonds need no fixed rate. Bonds stored without a
rate stay readable and calculate as 0. The stored document keeps the rate null through every later write
that leaves the coupon type and the missing rate as they are, so `MA002` still reports it.

`MA002` covers a missing fixed rate and a missing real rate. `VC004` lists stored 0% coupons for review as
Info: 0% can be right, so it opens no exception case.

A governed field edit is checked when it is staged by the same Write-mode mapping that publishes it, so an
edit that cannot publish is refused before anyone reviews it. A coupon type and its terms are one edit,
because neither can publish alone. Stage `assetSpecificTerms.couponStructure` with the type and the terms
it needs:

- `{"couponType":"Fixed","couponRate":4.25}` turns a ZeroCoupon bond into a fixed one.
- `{"couponType":"ZeroCoupon"}` turns a 0% Fixed bond into a zero-coupon one and clears the rate.

Stored terms the new type does not use are cleared. A stored term it does use is kept unless the edit states
it, so a floating bond keeps its margin and day count when only the index changes. That includes a term an
imported bond holds without a coupon type, or only in the older nested `coupon` object. State `null` to
clear a term. A stored value that cannot be read is refused by name until the edit states it. While a coupon structure edit is open, the single coupon fields cannot be staged, and the reverse.

## Who may create a security

The governance profile decides, and the rule is the same for people, the desktop and every automated ingest.

- `Standard`: a new security is created directly by whoever or whatever adds it.
- `Institutional`: a new security needs two people. It starts as a creation draft in the first person's
  name. A different person approves it, and it exists only once it is published. An automated ingest names
  the validated person or workload that ran it, and that name cannot approve the draft.

The rule covers the browser, the API, the desktop create and import, and the EDGAR, Polygon, Nasdaq
Trader, CSV and JSON ingests. A host that cannot stage a draft refuses with `GovernedCreationRequired` and
creates nothing. The Security Master service refuses a direct create itself, so a caller cannot skip the
rule. A staged draft is never counted or shown as a created security.

## Who recorded a cash-flow source

`PUT /api/security-master/{id}/cashflow-source` stores the signed-in person as `recordedBy` beside
`clientConfirmedBy`, the confirmer the request names. The two can differ, and neither is inferred from the
other. Every accepted assignment is also a row in the append-only `security_cashflow_source_history` table
(migration 083); assignments older than it have no recorder. A provider or calculated source does not
replace a client-provided one: the request answers `409` and changes nothing unless it sets `force`.

## Ledger accounts are read by SecurityId

NAV attribution, report packs and the fund trial balance read a SecurityId-keyed ledger account by that
identity. A renamed or reused ticker cannot change its classification, two securities that shared a ticker
keep separate rows and evidence, and an identity that cannot be read is reported missing instead of being
replaced by the ticker's current holder. Accounts posted before SecurityId keys still resolve by ticker.

The passport reads the open conflicts already recorded for its security, for either claimant of a shared
identifier. It does not rerun detection; the conflict list, exception sync and imports do.

## Corporate actions are read in their effective state

`GetEffectiveCorporateActionsAsync` applies amendments and cancellations and is the read for every
calculation. `CorporateActionRawReadRatchetTests` lists the few callers that need the recorded history. A
dividend accrued before its action was amended or cancelled is not settled at the old amount: settlement
skips it and reports that a correction is needed. Whether to reverse the accrual or post the difference is
the accounting owner's decision; neither is posted automatically.

## Structured-note valuation accounting

StructuredNote uses fair value through profit or loss, as decided on 2026-11-11. Its catalog
declaration selects `structured-note-fvtpl-v1` in the existing daily valuation route. Quantity is
face value; raw cost and market quotes use the class's percentage-of-par convention through
`LotQuantity`, so 1,000 face at 101 is worth 1,010. The journal recognizes only the change from
the retained monetary carrying value, with unrealized gain in revenue or unrealized loss in
expense. It does not repeat cumulative gains on subsequent valuation dates.

The existing valuation freshness policy, canonical Security Master identity, retained mark and
carrying-value evidence, period controls, draft submission, independent approval and posting
lifecycle remain authoritative. The draft retains its template version and treatment; retries
use the same mark fingerprint and corrected marks produce a new reviewable draft. Missing or
stale marks cannot produce a draft. StructuredNote remains outside the coupon/accrual accounting
event slice, so its FixedIncome taxonomy cannot authorize bond accruals or amortization.

## CertificateOfDeposit reviewed accrual anchors and retained terms

CertificateOfDeposit terms version 6 adds optional `issueDate`, `principal` and `paymentFrequency`.
They are versioned scalars: a record stamped below 6 neither decodes nor writes them, an unrelated
amendment cannot activate older-stamp residue, and a reviewed replacement stamped at 6 (or an
explicit clear) is the only activation path. The class's module registers the
`fixed-bullet-actual365-v1` recurring accrual policy; Bond and StructuredCredit keep their existing
policy and version-5 calculation evidence. See
[recurring journals](recurring-journal.md#declared-certificateofdeposit-accrual-profile).

Calculation replay uses an explicit frozen retained-terms reader for historical packets that predate
format declarations. It classifies only the verified retained view and preserves original receipt
bytes and hashes. Current-state reads and new captures require the declared format; malformed or
unsupported declarations remain refusals, retained as blocked receipts with no cash events.

## Retained review impact

Impact previews bind a draft's exact base and proposed terms to typed before/after calculation
evidence, conservative candidate books and known periods. Unavailable evidence remains unavailable.
`LotImpactUnverified` explicitly prevents exact live-lot or cross-fund impact claims, and released
report dependencies are recorded as unavailable until a report-lineage query is supplied. Approval
and publication recheck the retained dependency fingerprint; stale approved evidence requires a
fresh draft and workflow. PostgreSQL participants share a short, broad dependency guard and
canonical publication joins the ambient mutation. Dispatch occurs after commit. This bounded path
does not make every historical downstream handler transactional.

An individual passport draft freezes an explicitly selected fund profile; server authorization
establishes tenant/company ownership. The browser requires the retained content-hash receipt for that
security/revision/fund to be loaded and inspected before approve or publish. A displayed identifier
alone does not establish inspection, and the server still rechecks canonical/dependency authority.

## Bond workflow readiness

Use `GET /api/workstation/security-master/securities/{securityId}/passport/bond-readiness` with
`asOf` (economic time), `knownAt` (knowledge cutoff) and an optional `fundProfileId`. Both times
must include seconds and an explicit UTC offset. The knowledge cutoff cannot be in the future.
A signed-in operator needs Security Master view or modify permission, a tenant and a company.
When a fund is supplied, the service checks its ownership and access before reading the hierarchy.

`SecurityBondReadinessDto` identifies the governing stream version, effective and recorded times,
coupon kind and the two workflow decisions. Each `SecurityBondWorkflowAssessmentDto` includes
a status, code, reason and, where available, evidence time and model version. The class coverage summary remains a catalog view. A covered family or
approved profile alone cannot establish that a particular instrument has the required inputs.

| Workflow | Conditions checked for a supported active fixed or floating rate bond |
|---|---|
| Contractual income projection | Valid dated terms, a verified calculated source assignment known by the cutoff, eligible reset evidence and a successful base schedule with remaining payments |
| Quoted valuation | Dated price hierarchy, eligible observation and recording times, source age, currency, percent-of-par units and a successful application of the quoted model per 100 of face |

A missing historical reset blocks income even if a forecast curve exists. A dated zero fixing is
valid evidence. A missing price can block the quote while leaving a fixed coupon schedule usable.
The income check declines projections spanning different economic terms, compounded overnight
coupons and imported schedules. It cannot reconstruct a superseded source assignment from the
current one. The quote check uses the historical currency and requires a fresh price.

`Ready` applies only to the named calculation and inputs. `Blocked` identifies a failed prerequisite,
`Unsupported` identifies economics outside this check and `Unavailable` means evidence could not be
verified. Recheck after a revision, source, price, fixing, policy or scope change. The preview writes
no receipts. It establishes no holding, recognized income, execution eligibility or posting authority.

## What used a revision

`GET /api/security-master/{securityId}/revisions/{version}/usage` lists retained dependencies for an
exact event-stream version. An operator reviewing a published correction can look up the canonical version identified
by the retained impact receipt. The current list can span other authorized funds and include
later uses. Compare the relevant calculations, posting periods and released reports. A match establishes
use of an input. A restatement still requires the owning workflow to determine the effect and
authorize any action.

| Kind | Evidence used |
|---|---|
| `accounting-event-projection`, `journal-entry` | A projection names this version and, where posted, its journal. A traced acquisition or disposal also identifies its journal. |
| `tax-lot`, `journal-leg` | An atomic acquisition or disposal retained both reference versions. A lot mutation must match the same batch, source, journal, security and position. Average-cost basis redistributions are distinct from relief. A line must name the same instrument and position in that journal and period. |
| `position-valuation`, `price-receipt` | An indexed, server-retained bond valuation has matching security and price inputs and a verifiable intake receipt. The calculation points to its book and exact price selection. Shared price references appear once. |
| `certified-report` | A released report cites a traced journal for the security. |
| `backtest-run`, `strategy-evidence` | The run or saved research recorded this version as an input. |

The route needs `ViewSecurityMaster` or `ModifySecurityMaster`, a tenant and a company. Ledger,
strategy and report records also need their own permissions. Accounting records are limited to
books owned by that tenant and company. Lot, line and valuation lookups require an interactive
session and scoped ledger access. Valuations also pass the valuation book access check. The
server rechecks the retained calculation and its ownership before returning any price reference.

The route always reports `cash-flow-receipt` under `untraced`. A calculation receipt has no tenant
or company owner. The route never searches that store, so neither results nor truncation reveal
calculation activity. Sharing an instrument or a revision gives no rights to another company's
calculations. Receipt content and replay stay unchanged.

Ledger migration 110 adds nullable version pairs for new lot postings. Exact retries return their
original result. No migration assigns a version to an old lot or journal. Earlier unindexed
valuations, standalone price selections, other journal lines and digest-only or unversioned
research remain outside the verified list. A missing or unreadable dependency is a gap.
An empty `items` list never proves that nothing used the revision.

Each lookup takes up to 200 matching records before adding linked references. `truncated`
indicates additional matches or a bounded search. Unindexed scans examine at most 500 recent
records per source. Inspect `untraced` even when the list contains matches.

## Governed rate-unit repairs

Scalar rate-unit repair freezes exact security IDs/base versions, source field/schema, rate role,
chosen unit and evidence applicability. Vendor/class/issuer filters help discovery but do not prove
a common interpretation. The retained numeric scalar never changes. Every selected item receives
its own governed revision and subject-addressed workflow; the authenticated maker, submitter and
independent assigned reviewer remain distinct authority facts. Explicit publication and resumable
per-item outcomes preserve conflicts instead of extending an approval to changed records. Bond's
coupon structure still uses the full schedule migration path. Discovery is a bounded live scan;
projection gaps and changed overlapping rows cannot become zero missing records or a complete catalog.
See [operator repairs and evidence](../operators/security-master-repairs-and-evidence.md).

## Pool factor review and recovery

### Which balance a calculation uses

For a live calculated schedule, `GetProjectionAsOfAsync` uses the economic date to select
payments and curves. It selects published factors known at the start of the request, even
when the economic date is earlier. Use `BondCalculationContext.KnownAt` for an explicit
information cutoff and a retained receipt for exact replay. A live read creates no receipt.

For a supported bond or pool, the latest eligible publication for each effective date replaces
the contractual schedule entry for that date **in the calculation only**. All term periods
use the same publications. A payment reduces the face **after** interest through its date.
If two term versions disagree about principal within a coupon already selected from the
earlier version, reconcile the conflicting history before projecting. Fixed-bullet deposits
and leg-based schedules cannot apply pool observations. External schedules keep their own
source authority. Recording a factor leaves the cash-flow source's freshness unchanged.

New calculations for a single-stream fixed bond with declared conventions use
`bond-cash-flow-context-v12` when the terms contain a dated factor schedule, contractual
installments or a dated zero scalar. A standalone nonzero scalar keeps its existing
as-of treatment. The v12 model checks principal from issue before filtering cash by
the economic date. A dated scalar at or before issue sets the opening balance when it
is newer than the last applicable schedule point, as it does for a par quote. An undated
scalar represents the current balance. In the absence of applicable dated evidence,
original face less completed installments must explain that balance.

Each subsequent factor must agree with the balance after payments on its date.
Explicit installments keep their contractual dates. The remaining balance redeems on
the final coupon's adjusted payment date, including any payment lag. A zero factor on
that date can confirm redemption. Cash due today remains payable once, including when
the factor already reflects it. Interest accrues on the unrounded face. Each cash
amount is the difference between consecutive balances rounded to four decimal places,
so splitting principal into installments cannot create a rounding residual.

An unexplained movement, excess installment, conflicting dated scalar, or payment
alongside an opening factor at issue blocks the calculation. Review amendments that
move principal through a term boundary or change an already earned coupon. Coupons
that pay on the same day retain their individual accrual periods. Composing declared
and undeclared schedules is refused to preserve the ledger's evidence requirements.

Replay preserves the original result or refusal, including v8 bullets that omitted
factor changes and v11 schedules that applied earlier principal rules. Capture a new
receipt to assess a correction. Upgrade replay readers before sharing v12 receipts
and retain compatible readers for rollback. Older readers refuse unknown versions.

For example, a USD 1,000,000 pool pays 6% monthly on 30/360 and matures on 1 January 2027.
Its factor fell from 1 to 0.950 on 1 September. The trustee published the 1 October factor on
28 October and corrected it on 3 November. Both calculations include the same September
principal of 50,000 and the same October interest of 4,750.

| Information available in 2026 | October factor | October principal | Each November–January coupon | Maturity principal |
| --- | ---: | ---: | ---: | ---: |
| 1 November | 0.874 | 76,000 | 4,370 | 874,000 |
| 5 November | 0.861 | 89,000 | 4,305 | 861,000 |

Both schedules repay 1,000,000. The correction moves 13,000 forward and reduces remaining
interest by 195. Check settled payments and each book's lots before acting. An October
accounting preview with only September's factor evidence reports `FACTOR_STALE`. A lot
still carrying 0.874 blocks accrual against 0.861. Reconcile the difference with accounting
before drafting a correction. Reapplying the entire 89,000 to an already paid lot is unsafe.

### Recording and recovering observations

Use the deployment-global Security Master API under `/api/security-master/{securityId}`.
Read operations require ViewSecurityMaster or ModifySecurityMaster. Recording and recovery
require ModifySecurityMaster. A review case never authorizes or posts an accounting correction.

1. Record a reported factor with `POST /factor-observations`. Provide `effectiveDate`, `factor`,
   `source` and optional `evidenceRef`. A factor is a fraction in [0, 1] with up to 12 decimal
   places. Zero is explicit. Omitting the factor or date fails validation. Each submission appends
   evidence, even when the value is unchanged. A different factor for the same effective date
   requires one review case for that new observation ID.
2. If recording returns HTTP 202 with `caseStatus` of `Unconfirmed`, keep the returned
   `observation.observationId`. **Do not repeat the append.** If the response was lost or the
   operation was cancelled, inspect the retained rows first. Match the effective date, source,
   factor, actor and evidence reference. Escalate ambiguous matches.
3. Inspect `GET /factor-observations/recovery?take=50`. Each page identifies previous observations,
   prior factors, case IDs, status and deadlines. Page size is 1–100. Resume with the returned
   `nextStartId` as the inclusive `startId`, or inspect a known ID with `?startId={observationId}&take=1`.
   A foreign or absent anchor returns 404. `missingCases` counts only this page. Read to the end
   and repeat after concurrent writes or a case-store outage. A page is a live diagnostic snapshot.
4. For `Missing`, send an empty `POST /factor-observations/recovery/{observationId}`. Recheck the
   same ID. `Opened` creates just the missing case. `AlreadyRecorded` preserves existing evidence,
   assignment, review status and deadlines, including closed cases. `NotRequired` means the first
   observation or an unchanged value. A failed recovery can be repeated safely. The two-day SLA
   starts at the original recording, so delayed recovery can produce an overdue case immediately.
5. Review `GET /factor-history` for current terms and effective corporate actions. Each
   `reconciliation` entry compares same-date candidates. A signed difference is the candidate
   minus the selected factor. The latest recorded observation takes precedence, then the
   post-paydown factor, declared schedule and dated scalar. Compare paydowns on pay date or,
   if absent, ex-date. The action ID and observation lineage identify the evidence.
   For a reported 0.861, a 0.880 paydown and a 0.900 schedule differ by +0.019 and +0.039.
   These are factor units, not cash amounts. `SingleSource` cannot establish agreement.
   Conflicts without a schedule still appear here. The narrower terms-drift report is unchanged.

A latest observation can supersede an earlier report from another provider. The history view
does not establish provider consensus or reconstruct historical terms. Use retained calculation
receipts for replay. Inspect the applicable holdings, payments and accounting period independently.
Recovery is operator-triggered. Coordinate writer upgrades before relying on serialization, because
older writers do not acquire the observation lock. The in-memory store cannot survive process loss.
