---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-FSHARP
path: src/Meridian.FSharp
status: active
owner_lane: Strategy Analytics
last_reviewed: 2026-12-21
---

# src/Meridian.FSharp

## Purpose

FSharp contains deterministic functional models, calculations, and workflow support used by research, operations, governance, and domain logic.

## Layer responsibility

Price selection retains a versioned diagnostic alongside the golden-copy receipt. Replay validators accept explicit observation clocks. Market quality, loan projections and stress scenarios use synthetic or caller-provided inputs. See the [financial decision guide](../../docs/integrations/fsharp-integration.md#replaying-and-reviewing-financial-decisions).

This layer should keep functional domain calculations reusable and testable from C# application and workflow code.

## Key folders and files

- `Meridian.FSharp.fsproj` - main F# project boundary.
- `Validation/ReplayAvailability.fs` checks receipt, exchange, provider and correction times and completed bars before tick conversion.
- `Calculations/SecurityCalculations.fs` uses the shared bracketed bond solver through `BondPricingMathV2` for purchase and book yields. Retain `YieldModelVersion` with inputs and use `solveYield` for the refusal reason.
- `Operations/OperationsContinuityRules.fs` - pure status precedence rules for Operations Continuity.
- `Operations/ReportPackValidationRules.fs` - data-driven report-pack validation rules.
- `Operations/SensitiveActionPolicy.fs` - pure sensitive-action approval and segregation-of-duties policy.
- `Operations/TradingReadinessRules.fs` - trading readiness and evidence-completeness scoring.
- Functional models and calculation modules.

## Important workflows

Use this module for deterministic business-rule kernels shared by strategy, trading, accounting, operations, and governed reporting workflows. Keep C# services responsible for orchestration, DI, storage, logging, endpoint composition, and UI-facing DTO assembly.

## Portfolio risk

`Risk/Distribution.fs` provides population moments and cumulants of orders one through four
to C# callers. Use centered `Describe` for observed values. Use `DescribeWeighted` for finite
probability laws, never for signed portfolio weights. The
[method and fixtures](../../docs/engineering/distribution-analytics.md) distinguish these
from bias-corrected estimates and ordinary versus excess kurtosis.

`PortfolioRisk.Historical` copies the aligned return history, takes the R1 lower
quantile and negates it for loss VaR. Expected shortfall averages the worst tail
mass, including a fractional boundary observation. A 95% calculation needs at least
20 observations. `WeightedHistory` accepts signed, fixed weights and a row per
synchronous period. Residual cash earns zero. Compensated sums and a rounding
bound relative to gross exposure keep exact hedges from acquiring spurious tail
losses or volatility contributions. `TailContributions` splits that expected shortfall
across the input columns using the same tail, with rows tied at the cutoff sharing its
remaining mass equally, so the parts add up to the whole. `Diversification` returns annual
sample covariance, correlation and signed Euler contributions to annual volatility
in input column order. A hedge can contribute negatively. A constant column has no
correlation, and contributions are undefined for a portfolio with zero volatility.

`Scenarios.Evaluate` revalues signed equity, option and bond holdings with a single
set of shocks. Inputs include baseline equity and a high-water mark in base currency.
Price and FX shocks are relative changes, rates and credit spreads use basis points,
and volatility changes are additive fractions. The currency effect includes the
interaction with the price move. Concentrations use absolute marked value for gross
weights. Greeks are grouped by underlying and quote currency. Delta and gamma refer to
the local spot. Vega, theta and rho are translated to base money. Estimated exit costs
are half the stressed spread, reported separately from mark P&L. Zero capacity withholds
the aggregate exit estimate. The result is advisory and cannot authorize orders.

`HoldingScenarios` values one unit of a share or option after a price, volatility, rate and time
change. `Effects` moves each factor alone and reports what is left as an interaction, never spread over
the factors. `FindBreach` steps outward from no price move because options can make a loss rise and fall
again, then halves the first step that reaches it. Both modules change option terms through one
internal function.

## API contract notes

- `Risk/OrderValuation.fs` sizes orders and leg amounts from observed prices. C# supplies
  provider observations and passes a single valuation into the portfolio risk context.
  An undefined order or leg side cannot use a stated premium or package price in
  place of an observed quote.
- `Risk/BracketRules.fs` plans contingent exit checks in priority order. `RiskRules.fs`
  supplies the shared price bands, position reservations and exposure projections.

- Bond workflow conventions use the registered optional `BondWorkflowTerms` economic module.
  Typed overnight, indexation and coupon-entitlement fields retain explicit zero and false values.
  The v5 flat codec and economic-only replay share admission and serialization; historical records
  without the module keep their prior flat bytes and omit the additive economic field.

- Flat Security Master day-count fields, including bond coupon structures and swap legs, use the
  shared `Meridian.Contracts.SecurityMaster.DayCountConvention` enum. JSON accepts declared market
  spellings and enum names, writes canonical market labels, and refuses unsupported supplied values
  before saving. Invalid historical values remain readable as `Unknown`; common-only amendments and
  deactivations require an explicit complete terms repair so the original raw text is not erased.

- Security Master swap legs retain optional identifiers, pay/receive directions, spreads, index
  fixings, notionals, payment frequencies, and day-count conventions through serialization, plus
  the principal-exchange flag. Legacy legs may omit these terms. Supplied notionals must be
  positive and directions must be Pay or Receive; missing economics remain unresolved.
- A swap leg may also carry a `NotionalSchedule` (dated notional steps for an amortizing or
  accreting leg; positive, strictly ascending, within the swap's effective and maturity dates) and
  a `ResetSchedule` (strictly ascending reset dates with the fixing once observed). Both are empty
  for legs that do not track them and serialize as `notionalSchedule` / `resetSchedule` arrays.
- Bond terms version 5 retains the declared `bondWorkflow` conventions through F# domain mapping and serialization. Earlier versions remain readable without synthesizing missing fixing, inflation, principal, or signed-rate conventions.
- The bond economic definition carries the record's issue date, payment frequency, call flag and
  first call date, and issuer name in its maturity, coupon, call, and issuer modules, so a replay
  from economic terms alone keeps a callable bond callable.
- `assetSpecificTermsJson` stamps flat terms with the shared terms-format envelope for every kind
  except `CustomAsset`, whose profile owns its own document shape. Under stamp model S2, its stamp
  starts at `SecurityAssetClassCatalog.GetStampFloor` and rises to the highest introduction version
  among populated versioned terms the record holds (ADR-024, readable before writable). This floor
  includes required transform targets and is independent of the writable ceiling. Bond and
  CertificateOfDeposit can write through 3 and StructuredCredit through 4, while their undeclared
  documents retain floors 1, 1 and 2. They therefore serialize in three tiers: with nothing declared,
  at the floor with none of the versioned keys
  (`scheduleConventions`, `callSchedule`, `putSchedule`); with conventions only, at the block's
  version with the `scheduleConventions` key; with any call or put entry, at the schedules' version
  (3 on Bond and CertificateOfDeposit, 4 on StructuredCredit) with the block key and both
  `callSchedule` and `putSchedule`.
- `BondTerms`, `CertificateOfDepositTerms`, `StructuredCreditTerms` and `SwapLeg` carry a
  `ScheduleConventions` record (business-day convention, accrual adjustment, payment calendars,
  payment lag, roll, end-of-month rule, regular dates, direction, stub policy, coupon rate unit and
  coupon cash basis); `ScheduleConventions.empty` is the undeclared value. It is decoded only from
  rows stamped at or above the block's readable version, and serialized only from that version
  upward: `null` when nothing is declared, otherwise all twelve members in alphabetical order (on a
  swap, on every leg).
  A declared business-day convention or payment calendar fills the economic `Accrual` module of a
  bond, CertificateOfDeposit or StructuredCredit: the convention verbatim and the payment calendars
  as one joint calendar id, with no fallback to the common terms' holiday calendar.
- `BondTerms`, `CertificateOfDepositTerms` and `StructuredCreditTerms` also carry a
  `CallPutSchedules` record: `Calls` (`CallScheduleTerm`) and `Puts` (`PutScheduleTerm`), in stored
  order; `CallPutSchedules.empty` is the undeclared value, and `SwapLeg` carries none. A
  `CallScheduleTerm` has a required `CallDate` and eleven optional members (window end, exercise
  style and frequency, price, price basis and type, make-whole spread, partial redemption, minimum
  and maximum notice days, notice day type); a `PutScheduleTerm` has a required `PutDate` and the
  eight that apply to a holder put. Text members are kept verbatim, and their meanings are frozen in
  ADR-025. Both lists are decoded only from rows stamped at or above the schedules' version, and
  serialized only from that version upward: `[]` when none is declared, otherwise one object per
  entry in stored order carrying every member in alphabetical order, with `null` for an unset one.
  Read-mode mapping decodes them only when the row's own stamp reaches their introduction version.
  Write-mode mapping now accepts these lists on Bond, CertificateOfDeposit and StructuredCredit,
  subject to the shared schedule write rules; the readable-ahead guard still applies to any class
  whose writable ceiling has not reached a term's introduction version.
- The economic `Call` module of a bond, CertificateOfDeposit or StructuredCredit is filled under one
  rule, frozen with the schedules (ADR-025). On a bond and a CertificateOfDeposit only the class's
  scalar call terms feed `IsCallable` and `FirstCallDate` (bond `IsCallable` and `CallDate`,
  CertificateOfDeposit `CallableDate`), and `CallPrice` stays `None`. Declared entries feed
  `CallSchedule`, `PutSchedule`, `IsPuttable` and `MakeWholeSpreadBps`, sorted stably by date. An
  entry's price is carried only for a `Fixed` price on a `PercentOfPar` basis (an absent type or
  basis counts as each), `IsParCall` marks a carried price of exactly 100, `CallType` is `MakeWhole`
  for a make-whole entry and otherwise the exercise style, and `MakeWholeSpreadBps` is the spread of
  the earliest make-whole entry that states one. StructuredCredit has no scalar call terms: it gets a
  `Call` module only when it declares a call or put, with `IsCallable` true when it declares a call,
  and `FirstCallDate` and `CallPrice` left `None`; `NonCallPeriodEnd` never feeds it. The fill drops
  window end dates, exercise frequency, every put's exercise style and a make-whole call's, partial
  redemption, the notice members, price basis and type beyond the price gate and `CallType`, every
  make-whole spread but that one (including any on an entry that is not make-whole), stored order,
  and the price of an entry outside the gate (a make-whole floor or an accreted-value price), so a
  consumer that needs the full terms reads the domain record's `CallPutSchedules`, not the economic
  module.
- `StructuredProductTerms.FactorScheduleReference` carries the StructuredCredit record's free-text
  `factorSchedule` pointer as evidence lineage. The legacy upgrade no longer writes that pointer into
  the coupon payment frequency or the floating-rate reset frequency; both read `None` for
  structured credit until a typed term supplies them.
- `BondSubclass` excludes securitized products and bank loans. Historical flat labels reconstruct
  through `Other` without losing their spelling; create/amend invariants reject these labels and
  vendor aliases. Securitized instruments belong in `StructuredCredit`, bank loans in `DirectLoan`.
  Custom profile metadata naming securitized products must resolve through a registered
  StructuredCredit profile. Generic custom profiles cannot save this classification.
- `AssetClassRegistry` is the classification table every kind resolves through. Derivatives use
  `ListedDerivative` (exchange-traded, booked in contracts) or `OtcDerivative` (Swap, Cfd, FX
  forwards, NDFs, CDS, swaptions, caps/floors); FxSpot is `CashEquivalent` / `ForeignExchange`;
  InvestmentFund is `Fund` / `PooledFund`. Every class except OtherSecurity declares a family.
  Classification is derived on read, so a revision of this table changes current projections
  without rewriting retained events (ADR-022 amendment 2026-11-18).
  Its classification rows and `keyOf` arms, the `SecurityKind` cases and the
  `Interop.SecurityMaster` flat-writer dispatch sit between `<generated:id>` markers and are
  generated from the C# `SecurityAssetClassDeclarations` (W11-PACK-002). Edit the declaration and
  regenerate with `SecurityClassPlumbingGenerationTests`; see
  [Adding a Security Master asset class](../../docs/engineering/security-master-adding-an-asset-class.md).
- `SecurityMasterLegacyUpgrade.proposeStructuredCreditReclassification` builds the report-first
  StructuredCredit proposal for a legacy securitised row (ADR-022): a Bond in a securitised
  subclass, a CustomAsset whose `category` names a securitised product, or an envelope-less legacy
  custom row read back as OtherSecurity. It carries over par, coupon or index, maturity, seniority
  and the family the label implies; every required term the source lacks and every ambiguous label
  (`MortgageBacked`, `MBS`) is a blocker, so `ProposedTerms` exists only when nothing blocks. A bond
  that declares schedule conventions remains blocked with
  `structured_credit_schedule_conventions_unwritable`: reclassification does not carry the declared
  schedule. The bond's own issue date, payment frequency and day count do carry (terms version 7). Complete call/put schedules
  carry into the proposed version-4 terms when the target writer supports them, subject to full
  schedule validation. A blocked report retains their raw arrays for review.
- `IdentifierKind` includes `LoanX` and `Clip` for syndicated-loan identifiers, and `Uti`, `Upi`,
  `MarkitRedEntity` and `MarkitRedPair` for regulatory derivatives reporting; interop maps them to
  the matching C# `SecurityIdentifierKind` values.
- `SecurityTermModules` no longer carries `AccountingElections` or `Pci`. Amortization method,
  yield updates, cash-flow source and PCI designation are lot- and account-level accounting
  choices and live on the lot, not in security economics.
- C# callers should enter through C#-friendly interop wrappers and should not depend on internal F# domain types.
- Security Master identifier interop retains optional provider/source metadata for standard
  identifiers. For `ProviderSymbol`, the provider namespace carried by the identifier kind remains
  authoritative and contradictory provider metadata is rejected as structured validation.
- Operations kernels should remain pure and deterministic: inputs in, decisions/issues/statuses out.
- Trading readiness evaluates every supplied acceptance gate, including newly introduced and
  duplicate IDs. Any blocked gate blocks the aggregate; all supplied gates must be ready for
  ready status. Unsupported or missing statuses require review, and empty input remains unknown.
  Evidence summaries use the same status classification.
- Stream-oriented helpers should receive ordered, bounded inputs. Page large storage/backfill batches before crossing into F#, and keep `mergeStreams` / `bufferByTime` on timestamp-ordered streams so they can avoid whole-batch sorting and grouping.
- Sensitive-action policy evaluates explicit guardrails such as MFA, dual approval, privileged roles, and segregation-of-duties before C# services write audit or workflow state.

## Audit hardening (2026-11)

- **Position limit unwinds.** `RiskRules.positionLimit` always approves an order that shrinks a position on the same side of zero, or flattens it, even when the position is already over the limit. An order that crosses zero must still land within the limit.
- **Drawdown breaker removed (2026-12-15).** `RiskRules.drawdownCircuitBreaker` measured loss since
  inception and no host composed it. The enforced guardrail is the C#
  `RiskRuleRuntimeService.EvaluateDrawdownGuardrail`, which measures from a persisted high-water
  mark and fails closed when portfolio state is unavailable.

## Security Master governance controls (2026-11)

- **Shared-reference primaries are refused.** Create and amend validation rejects a UPI or Markit RED code as the active primary identifier (`primary_identifier_shared_reference`), using `SecurityIdentifierNormalizer.IsSharedReferenceKind`.
- **Kind-aware identifier normalization.** `SecurityIdentifier.normalizeIdentifierValue` delegates to `Meridian.Contracts.SecurityMaster.SecurityIdentifierNormalizer.NormalizeValue` through the exhaustive `SecurityIdentifier.toContractKind` mapping, and `kindName` is the mapped Contracts enum name (interop's persisted kind string reuses it). Duplicate and expiry checks use it, so the F# domain, the C# lookup and the stored normalized columns share one implementation. `SecurityIdentifierNormalizationParityTests` fails when a C# kind has no F# case. `validateIsin`, `validateCusip` and `validateLei` keep their signatures and delegate to `TryValidateFormat`, still rejecting values with punctuation the normalizer would strip. `validateLei` now applies ISO 17442 MOD 97-10 in written order (the former copy rotated four characters and rejected valid LEIs), and `validateCusip` no longer accepts the `*`, `@` and `#` private-placement characters, which the C# normalizer strips.
- **Primary identifiers rotate within one amend (integrity plan slice 2a).** `validateAmend` lets a primary identifier close at `EffectiveFrom` only when the same command adds exactly one primary of the same kind valid from `EffectiveFrom`, so a ticker change such as ABC → XYZ keeps the `SecurityId` and never leaves a gap or overlap in primary identity. Any other primary expiry is still refused with `primary_identifier_expiry_forbidden`. Only primaries the command itself closes count, so a later amend at the same instant as a rotation (for example the ISIN change of the same corporate action) is accepted.
- **Signed rates and protection above 100% are admitted (owner decision of 2026-11-29).** Create and amend no longer refuse a negative Deposit `InterestRate`, Repo `RepoRate` or CashSweep `YieldRate`; the `deposit_interest_rate_invalid`, `repo_rate_invalid` and `cash_sweep_yield_rate_invalid` codes are retired. `structured_note_protection_invalid` now fires only for a negative `PrincipalProtectionPct`, so protection above 1 is admitted. The application validator raises a Warning for each of these values, and `SecurityDefinitionValidationEquivalenceTests` proves both admission surfaces accept them.


## Build settings

`Meridian.FSharp.fsproj` treats FS0025 (incomplete pattern match) as an error, so a new union case,
such as a new Security Master asset class, cannot leave a match silently unhandled.
See the [Security Master extensibility review](../../docs/architecture/security-master-extensibility-review.md) (D5–D8) for status and open decisions.

## Diagrams

See `DIA-ASSURANCE-LOOP` in `docs/source/data/diagram-index.yml`.

## Bounded CD terms compatibility (2026-11-25)

The SecurityKind union cases remain unchanged. CD version 6 carries optional issue date, principal and
payment frequency through the existing economic modules, generated flat writer and legacy upgrade
path; `CertificateOfDepositTerms` gains a `Notional` module for the principal. Their introduction
stamps prevent older residue from activating in an unrelated amendment.
Existing event/module replay and absent-field serialization remain compatibility authorities; the
new recurring calculation profile belongs to the shared C# policy/kernel consumers. See
[CD accrual boundary](../../docs/domain/recurring-journal.md#declared-certificateofdeposit-accrual-profile).

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-FSHARP -->
| Roadmap item | Title |
| --- | --- |
| `W3-CONT-001` | Research to paper continuity |
| `W6-BTSTUDIO-001` | Backtesting studio evidence loop |
| `W10-PERF-001` | Portfolio and investor return measurement |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-FSHARP -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Validation

```bash
dotnet test tests/Meridian.FSharp.Tests/Meridian.FSharp.Tests.fsproj /p:FSharpTestSlice=MarketData --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.FSharp.Tests/Meridian.FSharp.Tests.fsproj /p:FSharpTestSlice=Domain --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.FSharp.Tests/Meridian.FSharp.Tests.fsproj /p:FSharpTestSlice=Operations --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
```

Use `/p:FSharpTestSlice=All` only when validating cross-slice F# changes.

## Change rules

Keep F# interop contracts explicit and covered by tests before changing C# consumers.

## Related docs

- `docs/ai/claude/CLAUDE.fsharp.md`
- `docs/source/generated/source-module-index.md`

`StructuredProductTerms.FactorScheduleEntries` retains dated factors in the typed economic model.
The StructuredCredit upgrade carries its canonical factor history into that module; the application
adapter emits nonempty history alongside the retained `FactorScheduleReference`. Empty histories
leave existing economic JSON bytes unchanged, while economic-only replay retains additive history
that a flat projection cannot express. Legacy passthrough remains a compatibility/replay concern,
not an accounting or reporting authority.

Daily direct-lending PIK, cash-interest and commitment-fee accrual use one-day shared schedule
periods and period-aware day count. Formula version one retains its existing amounts, including
Thirty360's Actual360 denominator and the terminal-date edge. Manual rate resets retain their
explicit request date; automatic reset and capitalization cadence require separate persisted policy.


ADR-027 S3-E codec records now store shared module records for exercise, currency pairs,
notionals, profile envelopes, listing detail, credit protection, structured payoffs, private
valuations, coupon structures, principal, swap legs, covenants, maturity, scalar rates, issuers,
pool detail, financing, sweep and funds. Forwarding getters preserve codec/read APIs without
another scalar copy. `Interop.SecurityStructures.fs` serializes the structural module homes;
the permanent legacy-event upcaster remains read-only. Replay tests cover each contracted group.

The completed field-home census covers all 32 class payloads and 52 canonical module types.
Equity capital retains preferred/convertible structures, exact raw-rate modules retain source
basis points and cadence labels, and the declared-schedule home retains complete windows,
notices and calendars. A reflection regression forbids adding per-class scalar storage again.
Legacy compatibility getters read their shared module; they do not keep a second value.
