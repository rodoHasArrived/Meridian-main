# Security Master Review Remediation Working Plan

**Status:** draft
**Owner:** core-team
**Reviewed:** 2026-11-11
**Scope:** Engineering
**Source evidence:** `6bcc7a0262ab0870cee32cb2cb344851e9da7e89` (slices 1–6);
`fc848789e637f3e241698c84b5415a1a9e0ed32d` (slices 7–9 and the consolidation decision, 2026-11-09)

This plan consumes the [October review consolidation](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/architecture/security-master-extensibility-review.md#consolidated-october-review-and-dispositions--2026-10-28),
including the dated observations and corrected prescriptions from #3111, #3188, #3196, #3220,
#3234, #3240, #3247 and #3263. It replaces #3240's unaccepted October 20 design as a current
working input. The immutable original plan is linked in the review's coverage ledger.

The order below is a proposed review sequence by correctness risk. It assigns no roadmap rank,
owner acceptance, release readiness or target date. Each slice needs a fresh source comparison,
its own focused regressions and required hosted checks before merge. A migration also needs the
repository's independent schema/storage review; this document grants no waiver.

## Slice 1 — Shared governed-write authority and independent profile approval

**Evidence:** D5. Enforce the enabled governed-amendment policy at the shared application seam,
covering HTTP and in-process WPF callers. Give approved publication an explicit authority path
rather than an unrestricted caller-provided bypass. Retain ordinary authorization checks.
Capture profile draft identity and enforce a different approver in every store-backed path.

**Proof:** direct edits refused with the option enabled through both clients; approved publication
still succeeds; direct edits retain documented behavior when disabled; same-actor profile approval
fails; independent approval succeeds. Test retained drafts and retry/concurrent approval behavior.

**Decision:** deployment default and legacy draft identity policy remain open; do not silently
turn governance on or invent a maker for old records.

## Slice 2 — Governed publication detects a stale field proposal

**Evidence:** D5. Capture the draft's canonical base version or field predecessor. At publication,
compare the field with that base, reopen/refuse a conflicting proposal, and preserve unrelated
concurrent changes. Retain the revision ID already stored in canonical `SourceRecordId`.
Expose whether the approved edit changed the golden record or remains overlay-only.

**Proof:** same-field change between draft and publish conflicts; unrelated-field change survives;
unchanged retry converges; maker/checker/publisher can be recovered through retained lineage;
unmergeable shapes have a visible, tested terminal or repair state. Pin transaction boundaries.

## Slice 3 — Stable classification labels and compatible historical reads

**Evidence:** D6. Replace adapter option/union `ToString()` serialization with declared label
helpers. Reconcile the instrument descriptor's intended taxonomy with the domain labels through
explicit mappings and exceptions. Decide how historical strings read without mutating old events.

**Proof:** every catalog class emits expected family/subtype; retained payload fixtures replay
before and after the change; certified-report grouping is pinned for affected classes. A display
repair cannot silently change stored classification or report grouping.

**2026-11-16:** the listed-option exercise-style label no longer comes from the union case's
`ToString()`; `CanonicalExerciseStyle` spells out American, European and Bermudan, and
`ExerciseStyleStoredLabelTests` pins them. Stored values are unchanged.

## Slice 4 — Declared rate semantics and explicit accounting disposition

**Evidence:** D10. First inventory each rate field's meaning and the already-readable schedule
conventions. Specify fraction/percentage-point/basis-point behavior per field, valid ranges and
negative-rate policy. Choose a legacy evidence/reporting and governed-repair policy; magnitude
alone cannot determine a legacy unit. Reuse ADR-024's readable-before-writable rollout.

For accounting, pin caller precedence and require a supported or outside-slice disposition for
catalogued classes. Keep any fallback for unmodelled external names explicit.

**Proof:** the same declared rate produces identical monetary results across cash-flow, accrual
and obligation readers, including sub-one values, zero, supported negatives and spreads; ambiguous
legacy data is identified without silent conversion. StructuredNote and other outside-slice cases
cannot enter bond posting through an unintended taxonomy fallback.

**Decisions:** canonical units/ranges, legacy rows and accounting treatment require domain-owner
review. The October 20 blanket `[0,1]` rule and all-fraction design are not accepted defaults.

**Implementation note (2026-11-04):** a local implementation adds `RateUnitNormalizer`,
`SecurityRateFieldUnits` and explicit catalog accounting dispositions. See the
[slice-4 disposition](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/architecture/security-master-extensibility-review.md#slice-4-disposition--2026-11-04-d10).
D3 decided 2026-11-05: undeclared non-zero rates block. Legacy fixed-income rows stop projecting
until they declare a unit, Security Master engine swaps cannot declare per-leg units yet, and readers
still treat negative rates differently. Canonical units and ranges, the repair path, the negative-rate
policy and StructuredNote accounting remain open. The legacy-fixture tests now assert the decision.

**2026-11-05 partial input (direct lending only):** `RateUnitNormalizer`
(`src/Meridian.Contracts/DirectLending/RateUnitNormalizer.cs`) is an explicit-unit normalizer
(Fraction / Percent / BasisPoints, no unspecified unit, no magnitude inference, field-specific ranges
allowing negative index, spread and floor). Only the new direct-lending
[PIK capitalization and reset-schedule terms](../blueprints/direct-lending-pik-capitalization-and-rate-resets.md)
use it. It is separate from the Security Master `RateUnitNormalizer`
(`src/Meridian.Contracts/SecurityMaster/RateUnitNormalizer.cs`) in the implementation note above; the
two may converge once canonical units are approved.

**2026-11-16:** the unit-to-fraction arithmetic now has one home, the Security Master
`RateUnitNormalizer.ToFraction`. The direct-lending normalizer and the two observed-fixing
conversions call it. Ranges, sign policy and error text stay per domain and still wait for the
canonical-unit decision.

**2026-11-19:** the Bond validator no longer refuses a negative `spreadBps`, which
`SecurityRateFieldUnits` declares signed (a floating bond at index − 10bp now validates).
`SecurityRateFieldUnitsValidatorParityTests` fails when a hand-written validator rule and the unit
table disagree on a rate field's sign or fraction range. Four known disagreements are listed in that
test, not fixed, pending the negative-rate ruling: `Deposit.interestRate`, `Repo.repoRate` and
`CashSweep.yieldRate` are declared signed but validated as non-negative. A fourth waits on the
canonical-range ruling: `StructuredNote.principalProtectionPct` is unbounded above in the unit table
but capped at 1 by the validator.

**2026-11-25 (review Priority 1, step 2):** DirectLoan and Swap gain economic consistency rules at
Warning severity, so existing records can be counted before any rule is promoted to Error. Warnings do
not block a write. DirectLoan: a spread with no reference index, principal-schedule dates that are not
strictly increasing, a principal payment of zero or less, and a payment after maturity. Swap legs: a
Floating leg with no index, a Fixed leg with no fixed rate, no day count or no payment frequency (unless
the record declares one for the cash-flow fallback), and notional-schedule dates that are not strictly
increasing. Leg currency and leg type were already required by the schema. The review's floor ≤ cap,
commitment ≥ funded and schedule total ≤ principal checks are not possible: the DirectLoan schema has
none of those fields. The write golden now records the two leg-convention warnings on its Swap fixture.

**2026-11-25 (review Priority 1, step 3):** precision and currency cleanup.
- `SM_CURRENCY_NOT_ISO4217` (Warning) reports record, pair, settlement, NAV and swap-leg currency
  codes that are not ISO 4217 or an accepted market code (CNH, GBX); crypto pair tickers are skipped
  through the catalog fact `PairCurrenciesAreAssetTickers`.
- Migration 070 widens the OTC `numeric(28,10)` columns to unconstrained `numeric`, as 058 did for
  the schedule projections. Ordinal 069 is left to open PR #3603, which must merge first or
  renumber. Its `alter-column-type` waiver is proposed and awaits owner review. Other bounded
  Security Master columns (for example the `numeric(12,6)` rate projections) are not changed.
- Prepayment survival is decimal (`survival-cpr-smm-psa-v2`); v1 runs replay unchanged.

**2026-11-29 (owner decisions):** the step 1 disagreements are resolved and the parity allowlist is
empty.
- Negative `Deposit.interestRate`, `Repo.repoRate` and `CashSweep.yieldRate` are legal, as the unit
  table declares. Each validator rule is now a Warning (`SM_DEPOSIT_INTEREST_RATE_NEGATIVE`,
  `SM_REPO_RATE_NEGATIVE`, `SM_CASH_SWEEP_YIELD_RATE_NEGATIVE`) instead of an Error.
- `StructuredNote.principalProtectionPct` above 1 (100%) is legal and the unit table stays
  unbounded above. A value above 1 raises the Warning `SM_STRUCTURED_NOTE_PROTECTION_ABOVE_FULL`; a
  negative value is still the Error `SM_STRUCTURED_NOTE_PROTECTION_INVALID`.
- The parity test compares only Error-severity rules, because a Warning flags a legal value.
- The OTC precision migration landed as 071 (#3824 took 070; #3806 carries 069). Its
  `alter-column-type` waiver is approved.

## Slice 5 — Audit evidence contracts before storage/serialization changes

**Evidence:** D7. Classify each mutable row (cash-flow source, entitlement, field provenance and
conflict outcome) as reconstructible current state or independent history. Cover every host's
provenance composition. Design append-only protection for economic events around the existing
backfill history; define recorded identifier history separately from valid-time identity.
Version governance payload types and keep compatible readers for stored JSON naming/shapes.

**Proof:** mutation/removal/truncate refusals where append-only is required; rollback and
concurrent-write tests; history reconstructed with explicit valid/recorded cutoffs; old payload
fixtures read unchanged; canonical event/projection/provenance commit atomically. Independent
schema/storage review remains a gate for migrations and destructive-operation waivers.

**Progress (2026-11-04):** identifier recorded history (migration 062) and versioned governance
payloads with captured version-1 fixtures are implemented; see the
[D7 slice-5 disposition](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/architecture/security-master-extensibility-review.md#d7--audit-history-and-serialization-distinguish-current-state-from-retained-evidence).
Row classification, the WPF provenance composition and migration 062's independent review remain open.

## Slice 6 — Remaining catalog, identifier and consumer convergence

**Evidence:** D1, D3, D4, D8, D9 and D11. Separate small changes by owner:

- Replace the WPF multiplier substring rule with the same declared fact the workbench uses.
  (Done before 2026-11-04. On 2026-11-06 the WPF conflict-routing substring rule also moved to
  declared field names; see the D9 disposition in the review.)
- Cover reverse instrument mapping and readiness projector mapping, including explicit ambiguity
  and outside-slice exceptions; retain conditional quality rules beside generic required terms.
- Align identifier normalization/check digits at a dependency-safe seam, retaining provider and
  listing/venue distinctions; compare C#, F# and retained SQL fixtures.
- Declare profile-to-class resolution and cash-flow term roles with precedence/legacy rules;
  give the pack registry an agreed typed purpose or preserve it as informational documentation.
  (Pack registry: informational disposition recorded 2026-11-04. On 2026-11-09 the built-in shared
  coverage was declared and checked, and the candidate overlap rule gained the planned axis; see the
  D9 disposition in the review. Profile-to-class resolution closed in the 2026-11-10 close-out;
  cash-flow term roles and the resolver's spellings closed 2026-11-13, see the review's D9 leftovers entry.)
- Verify actual ledger/NAV/risk/client consumption of income, factor, corporate-action and
  unitized-lot capabilities with retained end-to-end examples. Keep override enrichment fields
  separate from economic-term fields.
- Reassess specialized Option projection and CustomAsset projection separately. (Option reassessed
  2026-11-10: it stays specialized by owner decision; see the D9 disposition in the review.) Codec generation
  must preserve retained economics and precise refusal paths. Existing graph/OTC/curve/schedule
  increments and their acceptance limitations remain owned by their ADRs and resolution sections.

**Proof:** coverage fails when a mapping/consumer is omitted, retained values keep their meaning,
and no unrelated operational override field disappears. Each implementation updates the rolling
review with a dated disposition and exact validation evidence; it does not add another unchanged
scheduled-review PR.

## Slice 7 — Term-form parity contract between the shared model and the browser mirror (2026-11-09)

**Evidence:** D9; the [2026-11-09 verification pass](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/architecture/security-master-extensibility-review.md#verification-pass--2026-11-09--dual-model-audit-reconciliation).
The registry schema is already served (`/api/security-master/asset-classes[/{assetClass}]`) and
the dashboard passport editor already builds its term fields from it; the original "serve the
schema to the browser" scope was stale. What D9 still named open: the browser mirrors
`SecurityAssetTermFormModel`'s grouping, choice and validation rules by hand
(`security-passport-schema-fields.view-model.ts`), with nothing asserting the two lanes agree.
Pin the parity as a generated contract: a .NET golden test emits a fixture from
`SecurityAssetClassRegistry` + `SecurityAssetTermFormModel` (every class's served fields, pickable
keys in form order, closed value choices, and each editor kind's validation verdict over a fixed
input corpus), and a dashboard test replays the same fixture through the TypeScript mirror.

**Proof:** the fixture regenerates deterministically and the .NET test fails on any schema or
form-rule drift from the committed copy; the dashboard parity suite fails until the mirror
matches the regenerated fixture; the mirror's number, integer and date rules match the shared
model's invariant parsing on the corpus (sign and group separators, `long` range, real calendar
dates). Known out-of-corpus host-parsing esoterica (misplaced group separators, beyond-`decimal`
magnitudes) stay with the authoritative server validator and are documented in the test.

**Scope note:** which screens launch the schema-driven editor, and retiring the pre-schema bond
panels, stay with the web/WPF parity lane (`W8-WPF-PARITY-001`), not this slice.

## Slice 8 — Descriptor-owned consumer rules: sub-type, routing keywords, quote convention (proposed 2026-11-09)

**Evidence:** D3, D9, D10; the 2026-11-09 verification pass. `DeriveSubType` maps 11 of 32 catalog
classes in `Meridian.Ui.Shared`; `MultiAssetCoverageReadService` infers the asset class from
keywords (any evidence shape containing "factor" reads as `Bond`); `LotQuantity.ValueAtPrice`
hard-codes percent-of-par for every `FaceValue` lot. Move each rule onto declared descriptor
facts, following the slice-6 pattern (`LotUnit`/`LotMultiplierTermKey`, conflict-field
categories): derive the sub-type from the catalog, replace keyword inference with declared
evidence routing or an explicit unresolved state, and add a declared quote-convention fact that
the pricing conversion reads.

**Proof:** sub-type coverage fails on an omitted class; no coverage routing depends on substring
matching; the same face-value quote prices identically before and after for every retained
fixture; a non-percent-of-par instrument can declare its convention without touching
`LotQuantity` consumers.

**Decision:** the quote-convention vocabulary (percent-of-par, per-unit, yield-quoted, …) needs
domain-owner review; magnitude or class-name inference is not an accepted fallback.

**Implementation (2026-11-09):** the sub-type derivation reads the F# `AssetClassRegistry`
(three pinned legacy workstation spellings, Equity declared sub-type-ambiguous);
`MultiAssetEvidenceClassRouter` replaces the coverage read model's substring inference with
exact-token routes over the produced evidence vocabulary, unresolved outside it; the catalog
descriptor declares `QuoteConvention` (defaulting from the lot unit so no price changes), and
`LotQuantity` gains the convention-aware overload plus `QuoteConventionFor`. See the
[slice-8 disposition](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/architecture/security-master-extensibility-review.md#slice-8-disposition--descriptor-owned-consumer-rules--2026-11-09).
Open from this slice: moving class-aware pricing callers onto the convention overload when a
class first declares a non-default convention, and the quote-convention vocabulary decision
above.

**2026-11-25:** the owner chose a `Balance` convention for Deposit and Repo: valued at outstanding
balance plus accrued interest, never from a quote. `LotQuantity.ValueAtPrice(price, Balance)`
returns the balance, both classes declare it, and the asset-position market-value service blocks
them (`BalanceValuationUnavailable`) until a balance adapter exists. The class-aware callers that
exist today (fixed-income accrual, the amortization bridge, the structured-note template) never
receive Deposit or Repo; the unit-kind overload used by backtesting lots still prices any
face-value lot as a percent of par.

## Slice 9 — Measure the ADR-024 retirement gate; drain through stamped writes (2026-11-09)

**Evidence:** D1, ADR-024 decision 5; the 2026-11-09 verification pass. The originally proposed
remedy — a migration backfilling `termsFormat` into stored payloads — is the alternative ADR-024
explicitly rejected (rewriting stored blobs mutates event-sourced history and makes a
misclassification permanent), so this slice was re-scoped to what the accepted design still
lacked: the decision-5 gate count was not measurable anywhere. Every write already stamps the
tag, migration 042 already records the classification in the non-destructive `terms_format`
column, and the population drains organically as records are rewritten by ordinary writes.

**Implementation (2026-11-09):** the data-quality scan reports rule `TX003` for each active
record whose terms declare no `termsFormat` (naming the family the shape rule infers), and
`SecurityMasterQualityReportDto.UntaggedTermsPayloadCount` gauges the whole stored population,
inactive rows included, mirroring the decision-5 SQL through the same
`SecurityTermsEnvelope.GetDeclaredFormat` reader every consumer uses. The quality-report
endpoint already serves both workstations, so each governed deployment's backlog is readable
evidence.

**Proof:** an untagged row raises TX003 naming its inferred family; a stamped row raises none;
the gauge counts inactive rows a scan skips; a fully stamped population reports zero.

**Open (the ADR's separate, later change):** when every governed deployment reports zero, retire
the shape rule and the reserved-2 routing behind a replay-only legacy upcaster, so a new untagged
payload fails with a precise error instead of being inferred. That change re-reads ADR-024
decision 5 and is not implementable from this repository alone — it needs the deployment
evidence this slice makes visible.

## Decision — single economic model consolidation (recorded 2026-11-09, not an accepted slice)

The 2026-11-09 pass records the proposal to make `SecurityTermModules` canonical, retire the
`SecurityKind` bridge (`SecurityMasterLegacyUpgrade.fs`, `SecurityMasterMapping.cs`,
`SecurityEconomicDefinitionAdapter`) and remove `retainedEconomicTerms`. This is a domain-owner
decision, not a slice: it supersedes guarantees the rolling review currently pins (D1's retained
economics and explicit refusals; slice 3's historical reads without rewriting retained terms) and
needs a payload-upgrade design, replay-compatibility proof and an event-versioning ruling before
any implementation starts. Slices 7–9 are deliberately shaped to stay useful under either
outcome.

*2026-11-09:* the decision writeup is
[ADR-027](../../adr/027-single-economic-model-consolidation.md). Its evidence reframes the
question — the event store already writes the economic definition on every command path, the
economic serializer covers 14 of the 25 modules so flat is the silent system of record for the
rest, and the duality lives in the write-path round trip and the projection codec. It defines
three gated stages (lossless flat codec ending `retainedEconomicTerms` for new writes; commands
onto `SecurityEconomicDefinition`; schema-generated codec arms) with the three preconditions
above mapped onto them. **Accepted by the domain owner 2026-11-09**; stage 1 proceeds as slice 10
below, and stages 2–3 start only after it completes.

## Slice 10 — ADR-027 stage 1: a lossless flat codec (in progress 2026-11-09)

**Evidence:** ADR-027 stage 1; the upcaster's own loss ledger
(`SecurityEconomicTermsV2ToAssetSpecificTermsUpcaster.DroppedModules`, the
`EnsureScheduleModulesRecoverable` refusals, and `retainedEconomicTerms`). Each increment makes
one lost module class recoverable through declared flat homes, never by rewriting a stored
payload; `retainedEconomicTerms` keeps riding beside the flat keys until the last increment,
then stops being written for new writes while fold-on-read keeps serving retained history.

**Increment 1 — the Call module's schedule lists (implemented 2026-11-09).** For a class that
declares the flat `callSchedule`/`putSchedule` arrays (Bond, CertificateOfDeposit at terms
version 3; StructuredCredit at 4), the class-aware flattening recovers the economic Call
module's lists into those arrays in the frozen ADR-024 entry form, stamped at the arrays'
version, instead of refusing economic-only replay. Declared conversion semantics, pinned by
`SecurityEconomicCallScheduleFlatteningTests`: `callPx` is a percentage of par; a par call
without a price writes 100 at `PercentOfPar`; `callType` "MakeWhole" is a price type carrying
the module-level spread; every other label is an exercise style carried back verbatim — the
flat field preserves undeclared style strings (`WithVerbatimUndeclaredValue`) and the economic
upgrade copies them into `callType` unchanged, so the recovery keeps them (a 2026-11-09 Codex
review finding caught the first cut nulling undeclared labels, silently losing them on the
round-trip); members the
economic family never carried stay null under ADR-025's declared read defaults. Refusals narrow,
never vanish: accrual conventions refuse everywhere; schedule lists still refuse on the
class-independent route and for classes without the declared arrays; malformed lists and
populated-but-dateless entries refuse on every route
(`SecurityEconomicScheduleReplayRefusalTests`).

**Increment 2 — the Accrual module's conventions (implemented 2026-11-09).** For a class that
declares the `scheduleConventions` block (Bond and CertificateOfDeposit at terms version 2;
StructuredCredit at 3 — the Since-2 entry near StructuredNote in the schema belongs to `Swap.legs`), the flattening recovers the economic Accrual module's
business-day convention (verbatim, and only when
`SecurityTermConventions.TryParseBusinessDayConvention` decodes it) and its joint calendar (as
the block's one payment calendar) into the frozen twelve-member block, stamped at the held
terms' versions; at or above the block's Since the key is always present, null when nothing is
declared, per ADR-024's frozen fill. Unrecognized spellings, blank or non-string calendars, and
case-variant modules or members refuse exactly as the old guard did; classes without the
declared block (and the class-independent route) keep refusing.

**Increment 3 — redemption, issuer and fund members (verified complete 2026-11-09, no code).**
Source comparison against `SecurityMasterLegacyUpgrade.termsFromKind` shows the planned work does
not exist: every issuer and fund member a flat key feeds is already inverted by the class-aware
mappings (issuer name/program/institution across fifteen classes; all four fund fields on
MoneyMarketFund; fund family on InvestmentFund and PrivateFundInterest), the Redemption module's
only source is preferred-equity classification on the Equity route that refuses economic replay
entirely, and the remaining module members (`leiCode`, `ultimateParentName`, `issuerSector`,
`issuerCountry`, `factorDate`, `prepaymentAssumption`, `averageLifeYears`, `originator`,
`creditEnhancementPct`) are constant `None` in the fill — no flat key feeds them, so there is
nothing to invert and they correctly persist only through `retainedEconomicTerms`.

**Increment 4 — the structured-product factor schedule (implemented 2026-11-09).** For the one
class that declares the typed `factorScheduleEntries` array (StructuredCredit, Since 1, so the
stamp floor of 2 governs), the class-aware flattening recovers the economic
`structuredProduct.factorScheduleEntries` list into the flat array in the frozen two-member
entry form (`asOfDate`, `factor`), preserving stored order — closing a silent drop: before this
increment the dated schedule survived only inside `retainedEconomicTerms` while the flat row and
every projection built from it lost it, with no refusal recording the loss. Recovery is
fail-closed under the flat side's own invariants
(`SecurityMasterCommands.fs` `structured_credit_factor_schedule_*`): each entry needs the
canonical `asOfDate` (decodable ISO `yyyy-MM-dd`) and `factor` (number in `[0,1]`); dates must
be distinct and, ordered by date, factors non-increasing; null/all-null entries are unset and
skipped; non-array lists, non-object entries, members the serializer never writes, and
case-variant module or key spellings that declare content refuse
(`SecurityEconomicCallScheduleFlatteningTests`, `SecurityEconomicScheduleReplayRefusalTests`).
The cross-module `structured_credit_factor_after_maturity` rule stays with domain validation,
as increments 1–2 left notice/window rules. Non-declaring classes and the class-independent
route keep the pre-existing silent-retain behavior unchanged.

**Increment 5 — the 11 unserialized modules (implemented 2026-11-09).** The economic serializer
(`SecurityEconomicDefinitionAdapter.BuildEconomicTermsJson`) now emits every one of the 25
`SecurityTermModules`: `floatingRate`, `tradingParameters`, `creditRating`, `depositaryReceipt`,
`dividendSchedule`, `covenants`, `esg`, `venue`, `multiCalendar`, `inflationLinked` and
`sinkingFund` joined the original 14 under the same contract (every module key written, null when
the definition has no such module), appended after `structuredProduct` so existing fixtures
change suffix-only. Of the newcomers only `FloatingRate` (StructuredCredit's coupon-or-index,
CapFloor's index/strikes/reset) and `TradingParameters` (Commodity contract size, Cfd leverage,
Warrant multiplier) have producers in `termsFromKind` today — those flat-fed values previously
vanished from the economic family and survived economic-only replay only through the retained
flat document; the other nine are constant-`None` expansion modules that serialize as null until
a producer appears. DU labels ride through new F# `DividendFrequency.Label`/`CovenantKind.Label`
helpers beside the existing label modules. The conversion ledger adds all 11 to
`DroppedModules` (5 bridged / 20 dropped, coverage-pinned): the class-independent bridge does
not read them and they ride verbatim in `retainedEconomicTerms`, exactly as the original dropped
modules do. Recovering their flat homes on economic-only replay (CapFloor
`referenceIndex`/`capStrike`/`floorStrike`/`resetFrequency`, Commodity `contractSize`, Warrant
`multiplier`, Cfd `leverage` — the last needs a bespoke reciprocal transform) belongs to
increment 6's per-module identity work.

**Increment 6 — the identity gate ends the retained carry where it adds nothing (implemented
2026-11-09; stage 1 complete).** The class flattenings gained the inverses for the newly
serialized modules (CapFloor `referenceIndex`/`capStrike`/`floorStrike`/`resetFrequency` from
`floatingRate`; Warrant `multiplier` from `tradingParameters.contractMultiplier`), and
economic-only replay now runs a byte-identity gate: after flattening, the candidate (carry
removed) is rebuilt into its next economic document, and when that reproduces the source
byte-for-byte the carry is dropped — the flat row IS the document. Byte equality is the
strictest possible test, failing closed to keeping the carry on any difference or exception:
image documents written by the current serializer shed it (CertificateOfDeposit and
StructuredCredit twins did at this increment; Bond's floating-coupon twin did not then, and
does since the stage-3 contraction — every class's image now sheds it, pinned per class);
historical shapes and hand-written documents keep it with fold-on-read, and refusals refuse
unchanged. No stored payload is rewritten. Pinned by the derived-verdict gate theory over every
declared class, the class-aware retained pins (now per-class facts), and the regenerated corpus
golden whose diff is exactly the increment: the CD image sheds its carry on the rebuild and
amend-cycle paths, and the CapFloor/Warrant rebuilds recover their flat keys.

### Slice 11 — ADR-027 stage 2: commands and validation onto the economic definition

The ADR-named precondition landed first (2026-11-09): the **replay-compatibility corpus**
(`SecurityMasterReplayCorpusTests` over `tests/fixtures/security-master/replay-corpus/`), a
committed set of stored-event-shaped records whose rebuild, next-event, and amend-cycle bytes —
refusal messages included — are pinned in a committed golden with the received-file workflow.
Every stage-1 codec change and every stage-2 command-path move must leave the corpus green or
carry a reviewed golden diff. Planned increments, each corpus-gated:

- **S2-B1 — the economic validation surface (implemented 2026-11-09, no behavior change).**
  `validateDefinitionTerms` over `SecurityTermModules`, gated by the classification's canonical
  `TypeName` exactly as `validateKindTerms` is gated by the kind case, re-expresses every rule
  whose subject data has a module home — 54 error codes across 23 classes, enumerated in the
  committed `definitionExpressibleCodes` ledger (exposed as
  `SecurityMasterCommandFacade.DefinitionExpressibleCodes` beside
  `ValidateDefinitionInvariants`). `SecurityDefinitionValidationEquivalenceTests` pins the
  equivalence: every declared class's clean twin passes both surfaces; for every ledgered code a
  twin mutation trips both with the same code; the definition surface never reports a code the
  kind surface does not; and the mutation table must cover exactly the ledger. The three
  factor-schedule codes whose invalid shapes the codec gate
  (`SecurityEconomicScheduleValidation`) refuses before any validator runs are proven on both
  surfaces in `SecurityDefinitionValidationTests` (F#), which mutates the records directly —
  both surfaces carry them as defense in depth. Codes with no module home (option strike, swap
  legs, bond subclass/par/principal schedule/step coupons, currency pairs, notionals, CapFloor
  type-conditional strike requirements, CustomAsset envelope) stay codec-side and are exactly
  the ledger's complement, shrinking as modules gain homes. The kind → modules projection is now
  a first-class seam (`SecurityMasterLegacyUpgrade.modulesFromKind`) for S2-B2 to derive the
  definition at mapping time. Nothing on the write path calls the new surface yet.
- **S2-B2 — validation recomposed onto the definition surface (implemented 2026-11-09).**
  `validateKindTerms` is now a composition: `validateDefinitionTerms` over
  `modulesFromKind`, authoritative for all 54 ledgered codes on every write path (create,
  amend, record validation, the facade's standalone checks — the workbench term-block and
  profile-field validation sites inherit it through `ValidateKindInvariants`), plus
  `validateCodecOnlyKindTerms`, which keeps exactly the ledger's complement — the rules whose
  data has no module home. Nothing is checked twice and nothing dropped: the equivalence
  suite's mutation table pins the partition, and the switch changed zero verdicts (596 F# +
  5,593 C# SecurityMaster tests green, corpus and write goldens byte-identical).
- **S2-B3 — events derived from the typed record (implemented 2026-11-09).** The command
  services (create, amend, deactivate) derive the economic record through the new
  `ToEconomicRecord(record, projection)` overload whenever no profile-backed override replaced
  the projection's class or terms — the typed `SecurityMasterRecord` from the command result is
  authoritative, and the per-write encode → re-decode seam (`ToProjection` → `ToRecord`)
  disappears on those paths. A profile-backed override (CustomAsset resolution, envelope
  repinning) replaces the document after the domain command, so the overridden document stays
  authoritative there and keeps the projection-decode overload, as do event replay and
  rebuild — the decode's permanent read-only legacy-upcaster role. Byte-neutrality is pinned by
  `RecordAwareDerivation_IsByteIdenticalToTheProjectionDecode` over every declared class twin,
  plus the corpus and write goldens.
- **S2-B4 — term-block and approved-merge paths (verified complete 2026-11-09, pin only).**
  Source comparison shows the planned move already happened through composition: the workbench
  term-block and profile-field edit validations call
  `SecurityMasterCommandFacade.ValidateKindInvariants`, which since S2-B2 delegates every
  ledgered code to the definition surface; and the approved-merge handler
  (`ApprovedFieldEditCanonicalMergeHandler`) publishes through the ordinary amend route, which
  S2-B2 validates on the definition and S2-B3 derives from the typed record. The remaining
  `ToRecord(...).Kind` at the edit-validation sites is the flat → kind decode of the staged
  document — the codec boundary itself, which stage 3 (S3-D) shrinks, not a command seam. A new
  pin asserts the ledgered code (`structured_credit_current_factor_invalid`) surfaces through
  the workbench route, proving the term-block path shares the canonical amend's authority.

### Slice 12 — ADR-027 stage 3: the schema-generated flat codec (planned 2026-11-09)

Grounding: `SecurityAssetTermsSchemaRoundTripTests` already turned the schema table into a
"drift eliminator" for the encode arm's key sets — every class's serialized key set must equal
the declared schema field set, with byte-stable round trips over fully-populated payloads. What
stage 3 still owes D1 is per-field semantics and the retirement of the two hand-written arms
(the 32-class decode switch in `SecurityMasterMapping.ToSecurityKind` and the per-kind F#
Interop writer). Per the ADR, stage 3 starts only after stage-1 increment 6 (codec lossless)
and S2-B4 (codec single-purpose) land. Planned increments:

- **S3-A — codec-arm gap audit (completed 2026-11-09).** The dated gap table is in the review
  record: the suite already eliminates key-set drift, pins byte-stable round trips, fixture
  completeness and hand-picked vocabulary refusals; unproven are per-alias acceptance, per-field
  missing-Req and type-mismatch refusals, the systematic `OneOf` and `WithConvention` sweeps,
  and encode-side form rules — the S3-B/S3-C backlog, to be generated from the schema itself.
- **S3-B — the decode-arm sweeps (implemented 2026-11-09).** 387 schema-generated cases:
  per-alias write equivalence, missing-Req refusal, type-mismatch refusal, the vocabulary and
  convention sweeps. First catch: seven classes' declared aliases were unimplemented in the
  codec (silent optional drops under advertised spellings) — fixed schema-drivenly with
  `CanonicalizeDeclaredAliases` in write mode, ambiguous double-spellings refusing. The decode
  arm's real contract is now ledgered where it diverges from a naive schema reading: two-sided
  vocabulary enforcement, `ToleratedAbsenceDefaults` (eight Required booleans plus Bond
  subclass; since 2026-11-13 declared on the schema as `AbsentReadDefault`), `ToleratedMistypes` (the legacy factorSchedule pointer). See the review record.
- **S3-C — the encode-arm sweeps (implemented 2026-11-09).** 124 schema-generated cases:
  every written value carries its field's declared JSON kind (dates ISO, guids parseable);
  a minimal required-only submission writes every required key and invents no optional value
  beyond two committed ledgers (`WrittenOptionalDefaults` — ADR-025's Bond coupon pair — and
  `ConditionallyRequiredOptionals` — CapFloor's type-conditional strikes, the S2-B1 codec-only
  rule made visible); the written form is a fixed point of the codec for minimal rows as well
  as the full twins (the property S3-D must preserve per class); and the envelope rules hold on
  minimal rows, not only the fully-populated fixtures.
- **S3-D — schema-bound codec extraction (cohort 1 implemented 2026-11-09; continuing).**
  The extraction's shape, bounded by the typed-record boundary: every scalar read runs through
  the `SchemaBoundTerms` reader, which verifies against the schema table that the key is
  declared and read as its declared type — codec/schema drift throws with a named field instead
  of reading past the table; record construction stays per-class until S3-E. Cohorts 1–4 (FxSpot,
  Deposit, MoneyMarketFund, Commodity, CryptoCurrency, Cfd; CertificateOfDeposit,
  CommercialPaper, TreasuryBill, Repo, CashSweep, OtherSecurity, Warrant; Option, Future,
  FxForward, NonDeliverableForward, CreditDefaultSwap, Swaption, CapFloor, StructuredNote;
  DirectLoan, StructuredCredit, PrivateFundInterest, PrivateCompanyEquity, RealEstateHolding,
  CommitmentGuarantee, Swap — 28 of 32 classes)
  are migrated and ledgered
  (`SchemaBoundDecodeClasses`), each class's fully-populated twin exercising every bound read in
  the sweep suite; remainder is structural by design: Equity and Bond read through their
  bespoke classification/coupon-structure builders, InvestmentFund through its fund-profile
  reads, and CustomAsset stays the profile-envelope exclusion — their scalar portions bind when
  those builders are touched, and the sweep suite already asserts their schema conformance
  externally (sweeps, write
  goldens, corpus — behavior-neutral by the full namespace sweep). Bespoke arms remain for the
  structural decodes (coupon structures, schedules, swap legs, profile envelopes).
  *2026-11-10: S3-D is complete.* Equity, Bond, InvestmentFund and CustomAsset read their scalars
  through the schema-bound reader, including the reads inside the bond, equity-classification and
  profile-envelope decoders, so `SchemaBoundDecodeClasses` names all 32 catalog classes and a test
  holds it equal to the catalog. The reader binds nested objects to the inner shape the schema
  registers (`Equity.convertibleTerms`). Fourteen reads the schema cannot bind are committed in
  `UnboundCompatibilityReads` and enforced at run time: three keys of the envelope-less CustomAsset
  salvage, and the members of `Equity.preferredTerms`, for which the schema registers no inner
  shape. No schema field was added and no fixture, golden or corpus changed.
- **S3-E — shrink `SecurityKind`'s per-class records (scoped by census 2026-11-09).** The
  consumer census shows the precondition nearly holds already: outside the codec and domain
  spine, only four call sites touch any per-class record (`BondTerms` ×2,
  `StructuredCreditTerms` ×2); everything else is codec-and-spine only. The remaining
  dependency is module homes for the codec-only field complement (strikes, currency pairs,
  notionals, envelopes) — field-by-field expand/contract the owner sequences, in a successor
  PR, with the census as its starting evidence.
  - **S3-E1 — strikes (implemented 2026-11-10).** New `exercise` term module
    (`ExerciseTerms`: option right, strike price, strike rate, exercise style, underlying
    security, premium amount) homes the Option, Warrant, Swaption and CapFloor strike fields;
    Option and Future contract multipliers join `tradingParameters`. Fourteen rules moved from
    the codec-only validator to the definition surface (ledger and mutation table extended);
    the class-aware flattening recovers the fields on economic-only replay. The identity gate
    now tolerates exactly one difference — a module key added after the gate shipped
    (`ModulesAddedAfterIdentityGate`) that an image predates and the rebuild emits null — so
    serializer growth does not re-age stored images into carrying their retained document.
  - **S3-E2 — currency pairs (implemented 2026-11-10).** New `currencyPair` term module
    (`CurrencyPairTerms`: base, quote and settlement currencies, forward rate) homes the pair
    fields of FxSpot, CryptoCurrency, FxForward and NonDeliverableForward. Fifteen rules moved
    to the definition surface; FxSpot and CryptoCurrency keep no codec-only rule and gained
    class-aware flattenings, so their economic-only replays recover both required keys.
  - **S3-E3 — notionals (implemented 2026-11-10).** New `notional` term module
    (`NotionalTerms`: notional, denomination, committed, funded and unfunded amounts) homes
    the contract notionals of FxForward, NonDeliverableForward, CreditDefaultSwap, Swaption and
    CapFloor, the StructuredNote denomination, and the commitment amounts of
    PrivateFundInterest and CommitmentGuarantee. Eleven rules moved to the definition surface;
    FxForward, NonDeliverableForward and CapFloor keep no codec-only rule. Swap leg notionals
    stay with the structural leg decode.
  - **S3-E4 — the profile envelope (implemented 2026-11-10).** New `profileEnvelope` term
    module (`ProfileEnvelopeTerms`: profile id, profile version and the governed terms
    document) homes the three `CustomAssetTerms` fields; the economic document embeds the
    document as JSON. All seven CustomAsset envelope rules moved to the definition surface.
    An economic-only CustomAsset replay now returns the stored profile document whole (no
    marker, no retained carry) instead of reading as the OtherSecurity salvage; a document
    written before the module keeps the former route. The profile pin of a profile-backed
    row that resolves to a first-class class is not a record field and stays document-level.
  - **Remaining for S3-E.** The record-field contraction itself (removing per-class record
    fields now that they have homes) and the residual codec-only complement listed in the
    review record (structural decodes — bond coupon structures and principal schedules, swap
    legs, covenant entries — plus the scalar remainder: CDS reference terms, structured-note
    payoff terms, private-asset valuations, listing detail). Both wait on owner sequencing.
    *2026-11-11:* the owner sequenced both as follow-up pull requests; see the close-out pass
    below.
  *2026-11-10 (close-out pass):* the contraction has not started. Two limits apply when it does.
  ADR-027 keeps `SecurityMasterLegacyUpgrade` as the permanent read-only upcaster for legacy
  `SecurityProjection` events, so the bridge is confined, not deleted. And the residual complement
  above still needs module homes before those record fields can go.

## Close-out pass — 2026-11-10

Recorded in the review's
[close-out section](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/architecture/security-master-extensibility-review.md#close-out-pass--2026-11-10).
It implements the typed blocked outcome and ADR-025 increment 8f, completes S3-D, decides the
governance defaults (D5), closes the code-level parts of D6 and D8, moves conflict and profile
routing onto class-owned keys (D9), and acts on an agent-run review of migration 062 (D7). Open
after it: S3-E above; the owner's authorization of the migration 062 waiver; and the D10 choices
that remain the domain owner's (a repair path for undeclared legacy rates, a signed-interest
model, StructuredNote's accounting treatment).

*2026-11-11 (owner decisions):* the owner authorized the migration 062 waiver, accepted the three
D10 recommendations as the decisions, and sequenced the remaining code as follow-up pull requests
after the close-out pull request merges. Recorded in the review's
[owner decisions](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/architecture/security-master-extensibility-review.md#owner-decisions--2026-11-11).
At the time of the owner decision, the follow-up items were:

- **S3-E record contraction**, one field group at a time, each with its own replay-compatibility
  proof, including module homes for the residual complement listed above.
- **D10, undeclared legacy rates:** a governed per-record rate-unit field for the classes that
  cannot carry a `scheduleConventions` block, with no field default.
- **D10, negative rates:** readers that do not model signed interest block with a typed reason
  where the field permits negatives, and never floor.
- **D10, StructuredNote:** fair value through profit or loss from valuation marks, with no accrual
  posting, when its accounting template is added.


## Follow-through implementation — 2026-11-11

The follow-through replaces per-class scalar storage across all 32 `SecurityKind` payloads with
shared typed modules. Separate replay cases cover exercise/multipliers, currency pairs, notionals,
profile envelopes, credit protection, structured payoffs, private valuations, listing details,
coupon structures, principal, swap legs, covenants, maturity, scalar rates, issuers, pool detail,
financing, sweep/fund terms, equity capital, tranche contracts, debt/redemption facts, exact raw
rate/cadence terms, underlying swaps, rate conventions, commodity contracts, digital networks,
underlying exposure, settlement, classification labels, reference sources and fund shares.
Complete declared schedules retain every convention, exercise window and notice rule; the older
Call/Accrual modules remain compatible summaries. Conflicting populated summaries and malformed
complete-module documents are refused.

Computed compatibility getters preserve existing codec/read APIs without duplicated scalar
storage. A global reflection check requires every field of every per-class payload to use a
registered canonical module type. The permanent legacy upcaster and historical retained-document
fold remain; source events and historical refusal/rebuild outputs are not rewritten. Current
new-event output gains the explicit module homes. Old economic-only Equity documents without a
complete capital module retain their historical refusal; new complete capital documents recover
exactly, including preferred/convertible terms.

The new `rateUnit` term is an explicit per-record repair for scalar-rate classes without usable
schedule anchors. It has no default, is version-gated, survives economic replay and uses the
existing governed draft/review/approve/publish lifecycle. Raising this field's authoring version
does not authorize the calculation-only companion or swap-leg schedule blocks.

Current readers that cannot model signed interest return `NegativeInterestUnsupported` and no
partial output rather than applying an implicit zero floor. Contractual calculations that support
signed interest and frozen historical replay retain their own semantics.

The browser and WPF schedule books show typed declared-schedule results and blockers, plus the
effective governance profile, its source/latch, enforced requirements and ignored configuration.
Both consume the shared trust snapshot. Browser row labels distinguish puts and notice deadlines.

Pending migration 062 now checks the authorized apply conditions in the runner. Upgrades require
explicit stopped-writer and retired-legacy-writer attestations, acquire parent then child exclusive
locks without waiting, and refuse a backfill above one million identifier rows unless the command
timeout exceeds thirty seconds (or is unlimited). The locks last through commit/rollback; the
attestations describe deployment facts the database cannot infer. An already-applied 062 is not
rechecked. The shipped SQL and checksum are unchanged. See the governed-edit rollout for settings.

### Validation follow-up — 2026-11-11

The follow-through moved the data and left 55 rules reading the per-class record in
`validateCodecOnlyKindTerms`. With every field on a shared module those rules had a home, so
they now sit on the definition surface with unchanged codes and messages, each ledgered and
proven on both surfaces. The codec-only validator is removed: `validateKindTerms` is
`validateDefinitionTerms` over the kind's modules, and the ledger is the complete list of
term-rule codes.

Two defects found in review of an earlier, superseded design of this stage also held here and
are fixed. The retained-document fold no longer refills a value the flat row carries exactly
and an amendment cleared (`FlatAuthoritativeFields`). And an option's exercise style must be
one of the three spellings the flat decode reads back (`option_exercise_style_invalid`).

One limitation was recorded at merge and closed the same day: a directly built per-class record
could set a module member its class's flat row does not persist. `SecurityKindPersistence` now
lists, per class and embedded module, the members the row carries, and `validateKind` refuses
the rest (`term_member_not_persisted`) and a conflicting value in a member the row derives
(`term_member_value_not_persisted`). The list was derived from the flat codec's own round trip
and is held to it by `SecurityKindPersistenceTests`. See the review record.

A second gap in the fold is closed too. The fix above covered the stage-3 homes; a value in a
field the document carried before stage 3 (a call date, an issuer name, a reference index) was
still refilled after an amendment cleared it. The write path now flattens and rebuilds the
retained document's own flat row and treats whatever that rebuild populates as held by the row,
so only values the row never held fold back. Replay output is unchanged.

### Codec generation, cohort 1 — 2026-11-11

Stage 3's codec arms were asserted, not generated. Twenty classes now have both arms generated
from one binding table (`SecurityAssetTermsCodecBindings`): the decode arm in
`SecurityMasterMapping.GeneratedDecode.cs` and the writer arm in
`Interop.SecurityMaster.GeneratedWriter.fs`, both committed and held to the table by
`SecurityFlatCodecGenerationTests`. Behaviour is unchanged.

Cohort 2 (2026-11-12) added a module-level row kind and generated Deposit,
CertificateOfDeposit, CommercialPaper and CashSweep, so 24 of 32 classes are generated. Eight
remained hand-written at that point.

Cohort 3 (2026-11-13) added list, computed and multi-key row kinds plus per-class decode inputs.
It generated the five structural classes (Bond, Swap, DirectLoan, StructuredCredit,
CommitmentGuarantee), so 29 of 32 classes are generated.

Cohort 4 (2026-11-13) generated Equity and InvestmentFund, so 31 of 32 classes are generated.
CustomAsset is not generated by design: it stores the approved profile's document verbatim and has
no class keys to bind. Codec generation is complete. The same pass declared the inner shape of
`Equity.preferredTerms`, retiring eleven unbound-read ledger entries; only the three CustomAsset
legacy-salvage reads remain unbound. See the review record.

## Accrual and accounting follow-through — 2026-11-12

The S3-E contraction above is already complete and retains its per-group replay proofs. Accrual
windows now read shared lot exposure and the declared quote convention; recurring admission
remains Bond only, with unsupported factored lots refused. Empty blocked projections report
their block before checking for an empty schedule. Cash-flow context v4 stores row version 1
and measured accrual dates; frozen v0 serialization preserves v1–v3 receipts.

The unused whole-coupon helper and direct corporate-action poster have been removed from
production. Golden cases for historical corporate-action defects remain in test fixtures.
StructuredNote uses the existing governed daily-valuation workflow with an explicit FVTPL
template, source-mark evidence and approval; it remains outside coupon accrual accounting.

The canonical principal-only call/put mode binds reviewed full long-lot quantities and bases to
a retained disposal instruction. Approval, period checks and atomic disposal govern lot closure
and journal posting together. Interest, make-whole and short redemptions remain blocked on this
path pending their own allocation support.


## Unit-safe amortization and pool accrual — 2026-11-12

The follow-up removes the cost-basis service's assumed quantity unit. Amortization targets
economic face per recorded quantity, with separate factor adjustments and explicit rejection
of incompatible lot units. Decimal face-unit costs and retained exact monetary basis survive
relief without ten-place unit rounding.

Calculated fixed-rate Bond and StructuredCredit consumers accept typed daily holdings and
row-2 interest segments. Dated factors and explicit principal reconcile before projection;
source reference principal and pre-paydown held face scale interest exactly once. A scoped
read retains acquisition/disposal history and the final interest day when a full paydown
closes a lot. Recurring output remains an approval-bound accrual draft, excluding principal cash. The typed
path captures one version-pinned v5 projection; its receipt hash and model persist in the
structured recurring source evidence and survive draft restart without a source reread.

Context v5 retains these segments. Contexts v1–v3 keep row 0 and v4 keeps row 1, including
frozen JSON, hashes and arithmetic. Declared schedules, external/provider schedules, floating
economics, negative interest, stale sources and unsupported synthetic sinkers retain their gates.
Positive legacy Bond coupons still require a resolvable rate unit; this change does not add a
new Bond rate-unit declaration or lift the declared-schedule posting gate. StructuredCredit
uses its existing governed scalar unit declaration. Consumer admission is not proof that
every retained record satisfies these existing conditions.

Validation on the integrated branch: the .NET 10 build of `tests/Meridian.Tests/Meridian.Tests.csproj`
passed with `EnableWindowsTargeting=true`; 569 focused tests passed with zero skips, with Docker
PostgreSQL enabled. The filter covers cost-basis/relief precision, the source projector and bridge,
context receipt versions, historical lot reconstruction, recurring journal calculations/lifecycle,
draft intake, rate-unit parity and catalog coverage. The database regression executes governed
paydowns and a same-day disposal, restarts the store, and verifies final-day entitlement and scope.
An additional 122 lot-adapter, schedule-equality, compatibility and ledger-gate tests passed
with zero skips. A separate read-only agent financial review found no unresolved findings
after corrections.
Changed-file whitespace formatting passed. Maintained documentation generation converged; the
repository inventory and test coverage report were refreshed. Hosted checks remain the merge
authority. No migration or historical journal rewrite is introduced.

## F2 — SecurityId-keyed ledger accounts (decision 2026-11-25)

Review item F2 (2026-11-24) found that `LedgerAccounts.Securities(symbol, financialAccountId)` keyed
accounts by normalized ticker, so a ticker rename split one holding's account history. On
2026-11-25 the owner decided to key ledger security accounts by SecurityId everywhere.

Implemented together, so no holding is split between a ticker key and a SecurityId key:

- `LedgerAccount.SecurityId` and `LedgerSecurityKey`. Per-security factories and chart roles only
  accept a key; the ticker is retained for display.
- `ISecurityResolver.ResolveCanonicalAsync` is provider-less and returns typed
  `Resolved`/`Ambiguous`/`NotFound`. It is backed by
  `ISecurityMasterStore.FindSecurityIdsByIdentifierAsync`.
- The pre-trade `SecurityMasterGate` now refuses an ambiguous ticker and returns the resolved
  SecurityId. OMS admission stamps it onto the gateway-resolved order (`OrderRequest.SecurityId`)
  and refuses a caller-supplied SecurityId that disagrees. The fill processor stamps it onto
  execution reports that do not echo it, including child orders. The identity is retained on
  `OrderState.SecurityId` in the brokerage order recovery snapshot, so fills for orders recovered
  after a restart are stamped too. The dispatch-time Security Master recheck of attributed orders,
  including amendment replacements, refuses the order (`SECURITY_IDENTITY_CHANGED_BEFORE_DISPATCH`)
  when the ticker now resolves to a different SecurityId than the one admitted.
- Posting sites converted:
  - execution ledger consumer, automated fill accounting, posting candidates, operations posting;
  - paper trading (`ExecutionReport.SecurityId`, with a position-pinned key), block allocation
    (`AllocationResult.SecurityId`, required);
  - portfolio openings (canonical resolution), amortization bridge, fixed-income accrual, daily
    pricing and structured notes, automated journal drafts, book FX settlement;
  - manual journals and paper-session persistence round-trip the key.
- UI correction flows carry the account key. `ManualJournalEntryLineDto.LedgerAccountSecurityId`
  is copied into server-built reversal, rebook and correction-inverse lines. The browser
  (`ledgerAccountSecurityId`) and WPF rebook builders send posted lines back unchanged. Posting
  refuses a line whose account SecurityId names a different instrument than the line, or no
  instrument. Correction lines are never re-keyed automatically, so reversing an entry retained
  before F2 still hits its ticker-keyed account.
- `LedgerPeriodTrialBalanceLineDto.SecurityId` carries the account key on the period trial balance
  (browser `securityId`; omitted when null). A SecurityId-keyed holding is one row across ticker
  renames and never merges with a legacy ticker row; period-close projection and row-identity
  hashes key SecurityId rows by SecurityId while legacy rows keep their identity.
- Postgres migration `V_ledger_085` and SecurityId-aware account predicates.
- Retained journals keep their keys. `LedgerSecurityKeyMigration` reports old ticker keys mapped
  to SecurityId and proposes a governed reclass.
- Backtest ledgers stay run-local and ticker-keyed (`SimulatedPortfolio.SimulationKey`).

Tax-lot re-key (follow-through, 2026-11-25):

- `LedgerSecurityKeyRekeyService` plans one proposal per lot-carrying legacy account from the
  canonical mapping report and lists balance-only and blocked accounts.
- A legacy account whose lots span several book positions of the same security is re-keyed in one
  batch. The reclass journal has one debit and one credit per position, each dimensioned by the
  SecurityId and position and moving that position's lot basis. Each lot is checked against the
  position its instruction names. The batch row records the lowest position as its representative
  scope.
- A moved lot whose label already exists on the SecurityId-keyed account (open or closed) is
  relabeled to its first free `{label}~rekey`, `{label}~rekey2`, … form (up to eight attempts; the
  account is blocked after that). The instruction records the original and target labels for
  review. The store re-checks label occupancy under lock and applies the label with the re-key, and
  the `protect_tax_lot_account_key` trigger allows a label change only to the instruction's target.
  The record id is unchanged; wash-sale deferrals keep the label they recorded.
- Lots that predate canonical lot identity carry no Security Master or book-position identity;
  the schema records the two together. The planner lists their accounts under `AwaitingBackfill`,
  with the lot ids, instead of blocking them. Each lot is attributed through the governed open-lot
  backfill: retained acquisition evidence, independent review, then a human-operator apply. The
  next plan then re-keys the account, across however many book positions the backfill assigned.
  The re-key never invents an identity for a lot.
- An approved proposal posts one atomic `AccountRekey` batch: the reclass journal plus an in-place
  re-key of every open lot. It also copies the relief-policy history to the target key.
- Migration `V_ledger_086` adds the batch instruction column, widens the mutation-kind checks and
  adds the `protect_tax_lot_account_key` trigger.
- History, successor-ancestry and posted-ledger reconciliation readers accept the re-key.

Known follow-ups:

- A legacy account whose open lot names a different instrument than the resolved SecurityId is
  still listed as blocked by `LedgerSecurityKeyRekeyService`.

## Priority 2 — identity changes reach every consumer by SecurityId (started 2026-11-30)

Review Priority 2 (C2 + F1) makes a ticker or identifier change a non-event for every consumer.
The owner chose to deliver it in slices, starting with domain rotation; corporate-action routing
(step 2) will create operator-approved proposals, not apply changes automatically.

**Step 1 — primary-identifier rotation (done 2026-11-30, integrity plan slice 2a).**
- `SecurityMaster.amend` accepts a primary identifier closing at `EffectiveFrom` when the same
  command adds exactly one primary of the same kind valid from `EffectiveFrom`. Expiring a primary
  without a replacement, adding two primaries, or replacing with another kind or a non-primary is
  still refused (`primary_identifier_expiry_forbidden`).
- `SecurityMasterTickerChangeService` therefore works on a security whose ticker is its primary
  identifier. Before this change it was always refused there.
- The review's smallest increment (a rename producing two carrying accounts) is refuted for current
  postings: since F2 (#3770) per-security accounts, including the amortization bridge's carrying
  account, key by `SecurityId`. Accounts posted with a ticker key before F2 remain the step 3 gap.

**Step 2 — governed identifier changes (done 2026-11-30).**
- `POST /api/security-master/{id}/workbench/identifier-change` stages a ticker, CUSIP, ISIN or other
  identifier change as a Draft revision on the reserved `identifiers.change` path. It requires a
  justification and either an Evidence Vault reference or the corporate-action id, and refuses an
  old identifier that is not in force at the change date. The generic field-edit route refuses the
  reserved path.
- The change always needs an independent reviewer: the proposer cannot approve it. On publish,
  `ApprovedIdentifierChangeHandler` (order 7) applies it through the governed publication amender as
  a step 1 rotation, so the `SecurityId` is kept, and the amendment reason names the corporate action
  or evidence. A retried publish is idempotent.
- Accepting a `SymbolChange` or `NameChange` corporate-action source proposal that announces a
  `successorSymbol`, `successorCusip` or `successorIsin` on the same security opens one such proposal
  per identifier (`CorporateActionIdentifierChangeRouter`), with the acceptor as proposer. Nothing
  changes until another operator approves and publishes it. A change to a successor security
  (`NewSecurityId`) stays an exchange for the accounting projection; cancelled actions are skipped;
  routing is idempotent, runs again on a replayed acceptance, and never fails the committed
  acceptance.

**Step 3 — legacy ticker-keyed accounts resolved by era (done 2026-11-30).**
- `LedgerSecurityKeyMigration.ResolveLegacyTickerAsync` resolves a legacy ticker at its account's
  first and last posting instants (`LedgerLegacyPostingWindows` reads them from the journal store).
  A renamed ticker still maps to its security; a ticker reused within the posting window is
  Ambiguous and stays unmapped. With no window, or no resolution inside it, it falls back to the
  report instant as before.
- The mapping report, the re-key plan (`LedgerSecurityKeyRekeyService`) and the mark-to-market
  carrying-value source use it, so a holding renamed ABC → XYZ carries its ABC-era legacy balance.

**Step 4 — valuation and paper positions keyed by SecurityId (done 2026-11-30).**
- `PositionRecord` carries an optional `SecurityId` (omitted when null, so retained snapshots are
  unchanged), stamped at brokerage snapshot capture.
- Daily valuation resolves a SecurityId-keyed position to the ticker in force on the valuation
  date, so the mark source is asked for the current ticker after a rename; it fails closed when no
  ticker is in force.
- A paper fill whose own `SecurityId` matches an open holding held under an older ticker re-keys
  that holding, so the rename keeps one position and one ledger account. Canonical-accounting paper
  sessions keep their ticker key because they recover holdings by the retained ticker.

**Review fixes (2026-11-30, Codex on #3839).**
- The rotation rule counts only primaries the command itself closes, so a second amend at the instant
  of an earlier rotation (the routed ISIN or CUSIP change after the ticker change) is accepted.
- An identifier change publishes under an impact receipt: validation expects its own merged version.
- `AlreadyCanonical` requires the complete rotation; a change to a value the security already carries
  is refused before review.
- Legacy posting windows ignore journal legs outside the requested dimension scope.
- Only an open-ended identifier can be changed, so a backdated rename cannot open a second identifier
  beside a later successor.
- A legacy account whose ticker named this security and another inside its posting window fails the
  carrying-value read rather than being dropped from it.
- Valuation keeps the captured canonical symbol for a security that never carries a ticker (ISIN- or
  CUSIP-only); only a security whose tickers have all lapsed is blocked.

**Still open after Priority 2.**
- `LedgerSecurityKeyMigration.ProposeReclass` is not yet submitted by a production workflow; the
  balances it would move are now resolved by era, and carrying values already include them.
- Canonical-accounting paper sessions and symbol-keyed snapshots captured before this change
  (no `SecurityId`) still resolve by their captured ticker.

## Priority 3 — governed onboarding for every class (started 2026-11-30)

The owner chose the full slice (validated dry run, create-as-draft, browser form and economic summary)
and decided that a new security needs independent approval only under the Institutional governance
profile; the Standard profile keeps the direct create path for urgent onboarding. It is delivered as two
PRs: server first, then the browser.

**PR A — validated dry run and creation drafts (server).**
- The import plan validates each create row as the create itself would and reports `Refused` rows with
  their codes; rows repeating an earlier row of the file are `Duplicate`. The review's acceptance file
  (10 rows, 2 duplicates, 1 bad row) plans 7 create, 2 skip and 1 refuse and writes nothing.
- `POST /api/security-master/workbench/create` stages a creation draft; submit, approve and publish
  govern it, and publish creates the security. Under Institutional the direct create and import routes
  refuse (`GovernedCreationRequired`), and `import/plan?stageDrafts=true` stages one draft per valid row.

**PR B — browser.**
- `SecurityCreateDraftPanel`, a schema-driven create-draft form, with the plain-language economic summary
  (D4) on its review step. The summary names each rate's unit and flags an undeclared one.
- The Data screen's coverage card offers "New security", and "Master this" stages a prefilled draft.
- Exception-queue findings MA001 and MA002 open the asset detail passport editor with the maturity or
  coupon field preselected.
- WPF parity follows.

## Priority 4 — corrections are routed and their consumers known (started 2026-12-01)

The review endorses the #3662 plan's Phases 3–4 (transactional outbox and lineage) as already planned
there; they stay in that plan, and lineage waits on the D-LIN decision. The review's own addition is C3,
a receipt-diff preview, delivered first.

**PR 1 — bond cash-flow receipt diff (C3).**
- `SecurityCashFlowReceiptDiffCalculator.Compare` compares an impact receipt's retained Before and After
  calculations per payment date: old and new interest and principal, their deltas, the change kind, and
  whether the schedule date is on or before the economic date. It is derived on read; the receipt
  and its digest are unchanged.
- It refuses, with a status and reason and no periods, for an unsupported class, a missing or blocked side, or a
  `MarketInputsDiffer` receipt, so no zero delta is implied.
- `GET /api/security-master/impact-previews/{receiptId}/cash-flow-diff` serves it under the receipt
  route's scope and permissions, and the browser impact panel shows it as a table.
- Acceptance: a quarterly bond corrected from 5.00% to 5.25% shows every coupon date changed from
  12,500.00 to 13,125.00 and no principal change; identical terms show every date unchanged.
- WPF parity follows; the comparison is a shared contract the desktop can consume.

## Priority 5 — separate market observations from reference data, starting with factors (started 2026-12-01)

Owner decisions (2026-12-01): published factors are observations kept in the Security Master database
(D-FIX for factors), and the terms keep their contractual `factorScheduleEntries`. `main` already has an
append-only factor observation store (migration 078, `SecurityFactorObservationService`) whose
observations outrank paydowns and the schedule in `SecurityFactorHistoryProjector`.

**PR 1 — factor-drift report (read-only).**
- `SecurityFactorDriftAnalyzer` keeps each factor history's conflicts that involve the declared schedule:
  per date, the schedule, paydown (with its corporate action), current and observed factors and the
  largest gap. Conflicts between other sources are not terms drift.
- `GET /api/security-master/factor-drift` scans StructuredCredit records (capped by `take`, reporting
  `truncated`); the per-security factor-history route and the report share `SecurityFactorHistoryReader`.
- The Accounting screen's Security Master area shows it as a table linking to each passport.

**PR 2 — factor observations in calculations, as known at a date.** The owner chose (2026-12-01) that the
cash-flow engine applies observations.
- `ISecurityFactorObservationStore.ListEffectiveAsync(securityId, knownAt)` keeps the latest observation per
  date recorded at or before `knownAt`.
- `SecurityMasterCashFlowService` applies the observations known at the calculation's knowledge cutoff (or at
  capture) over the contractual `factorScheduleEntries`; the receipt retains them (`FactorObservations`, plus
  a manifest input) and replay applies the retained list. Receipts without observations are unchanged.
- Acceptance: October's factor observed at 0.874 on October 28 and restated to 0.861 on November 3. A run
  known at November 1 uses 0.874 and one known at November 5 uses 0.861; the C3 receipt diff shows no change
  before October, 13,000 more principal in October and lower interest from November.
- Still open: reconciling paydown corporate actions with the store, and folding fixings in (#3662 Phase 6).

## Correction preview follow-through — 2026-12-13

The [dated assessment](security-master-review-2026-12-13.md) revisits C3 and B1. Compare retained
bond and structured-credit schedules through the existing scoped receipt route. Payment dates
cannot establish settlement. Read the full-schedule figures alongside effective dates, retained
factor differences and knowledge cutoffs before investigating affected books. Preserve the immutable
receipt and leave decisions about restatement with accounting.
