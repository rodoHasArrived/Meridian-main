---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-LEDGER
path: src/Meridian.Ledger
status: active
owner_lane: Accounting and Ledger
last_reviewed: 2026-12-21
---

# src/Meridian.Ledger

`SecurityTradePosting` and `LotBasisRelief` use `Meridian.FSharp.Ledger.TradeAccounting`
for realized profit and single-lot relief. The C# ledger validates carrying value, selects
accounts and projects the retained financial facts into journal entries.

`WaterfallRules` in `Meridian.FSharp.Ledger` allocates partnership tiers and computes
European distributions at the fund currency’s precision. C# validates inputs and maps
allocations back to investors. `FixedIncomeAmortization` rounds cumulative cash targets
to two decimals and builds ordered debit and credit lines. The C# bridge and projector
retain schedule selection, posting guards and account resolution.

## Purpose

Provide shared accounting domain models and deterministic calculations for books, journals,
reconciliation, financial statements, lot economics and governed reporting evidence.

`LedgerTaxLotReliefProjector` orders adjusted lots and uses the shared `LotConsumption` walk.
The F# `TaxLotRelief` module prices those slices and allocates proceeds at the disposal's
retained precision. Unversioned discrete sales keep the historical final residual, version 1
preserves each parcel's economic sign, and average cost allocates the pool's net result.

The ledger filters, orders and deduplicates replacement acquisitions before calling
`WashSaleMatching`. Its source indices refer to the loss-only selections in relief order.
A zero-amount match consumes shares and must remain in the retained evidence. C# attaches
the source selections, accounts, policy and carried holding periods and builds the journal.

## Layer responsibility

Ledger owns accounting behavior and financial invariants. PostgreSQL transactions and persistence
belong to `Meridian.Storage.Accounting`; application services and shared workstation APIs own
orchestration and access enforcement. Keep rendering and inventory-role classification separate
from authority to approve or post journals.

## Key folders and files

- `Ledger.cs`, `JournalEntry.cs` and `LedgerEntry.cs` define balanced journal and balance behavior.
- `LedgerAccounts.cs` and `ChartOfAccounts.cs` define shared posting accounts and report hierarchies.
- `LedgerCashAccounts.cs` decides which accounts are cash: `IsCash` follows the naming convention, `IsPostingChartCash` accepts only `Cash` and `Cash (EUR)`. Call it instead of testing a name.
- `LedgerDimensionScope.cs` decides which lines a financial-account and dimension scope covers.
- `LedgerFinancialStatements.NetAssets` and `LedgerFinancialStatementBuilder.NetAssetsAsOf` give book net assets.
- `LedgerFinancialStatementBuilder.cs` and `LedgerReportPackBuilder.cs` derive accounting reports and retained evidence.
- `LedgerInventoryAccountRoleClassifier.cs` distinguishes source-backed non-lot assets from instrument inventory.
- `LedgerRunAttribution.cs` requires retained typed execution ownership and its exact matching run label; historical strategy labels alone provide no ownership proof.

## Important workflows

`DailyPortfolioPricingProjector` checks the selected mark and any skipped stale
evidence against the resolved freshness policy. Only the selected price affects
the journal. The draft retains rejected observations as separate evidence.

`LotBasisRelief.Allocate` freezes the requested slices and checks aggregate quantity
before invoking selectors. For individual lots it validates every open quantity
before reading any basis. Pooled relief uses the retained pool and skips the basis
selector. The final parcel reconciles the total at decimal precision. A positive
pool that cannot supply a positive share for each parcel is rejected.

`Ledger.GetEntries(account, from, to)` and `Ledger.GetRunningBalance(account, from, to)` read the
account's own lines from its balance index, in journal order (timestamp, then posting order), so
their cost follows that account's lines rather than the size of the journal.

`Ledger(LedgerPolicy)` binds a ledger to `IChartOfAccounts` and a functional currency: unknown
accounts, lines without currency and lines in another functional currency are rejected before
anything is posted. `PostLines` overloads without currency stamp the functional currency. The
backtest run ledger is bound with `LedgerPolicy.Trading()`; `new Ledger()` stays as a transitional,
unbound ledger for callers outside the posting chart. Durable, hash-chained run journals live in
`Meridian.Storage.Ledger.FileLedgerJournalLog`; see
[ledger architecture](../../docs/architecture/ledger-architecture.md#bound-ledgers-ledgerpolicy).

`JournalAccountingDate` gives the date that placed a retained journal in its accounting period: the UTC day it
occurred on, or the exchange trade date of an automatic fill. `LedgerReportPackBuilder` places journals by
timestamp, so a caller building a period pack posts `PlaceOnAccountingDate` copies and passes `occurrenceTimes`
to keep the real time in `gl-detail.csv`.

`LedgerJournalReversal` preserves explicit transaction/functional currency and acquisition FX
while swapping both functional and transaction debit/credit amounts. A correction never drops the
currency evidence from its immutable source.

The standard posting chart assigns explicit codes to registered roles, including fund capital, fees,
valuation, FX, fixed-asset and per-currency cash accounts. Accounts owned by a fund, investor,
broker account or fixed asset are registered only with that owner's id. Codes are permanent once posted. `StandardChartOfAccounts.Registrations`
lists every account with its type, normal balance and parent heading. Configured book charts
support a stable code per node within the tenant, company, and book. Active, pinned chart references
and optional line memos follow journal lines through persistence, exports, and reversals. Legacy
journal records retain their original serialization when these fields are absent.

Explicitly classified investing activities recognize either an asset carrying leg or a
liability carrying leg (short securities payable). A short cover with retained investing
classification reports its actual cash cost while preserving the booked realized result.

Optional intercompany agreement/revision, chart-node/binding and transaction identities retain
source provenance on immutable journal legs. Null fields are omitted to preserve historic evidence
serialization. Reviewed legacy-attribution sidecars add missing historical identity without editing
posted legs; consolidation output remains a separate reviewed overlay. See
[the domain dictionary](../../docs/domain/intercompany-agreements-and-entity-lifecycle.md).
Cost-basis relief uses monetary cost per recorded quantity. Face-value amortization targets the
economic face represented by that quantity and retains decimal unit-cost precision; share rounding
is unchanged. Unaffected lots retain their exact basis. Known exact whole-lot basis follows each
split, factor, amortization, capital-return and wash-sale monetary transform.

`LedgerTaxLotBasisAdjuster.Apply` indexes explicit lot targets within each invocation and merges
their sorted ordinals with shared/security-scoped adjustments. It preserves full input validation,
stable economic ordering and the existing admission predicate while avoiding repeated scans of
unrelated lot adjustments. No state is cached across accounts or calls. Shared-only adjustment
populations still require per-lot predicate evaluation. See the
[measured tax-lot performance review](../../docs/engineering/runtime-performance-tax-lot-review-2026-12-10.md)
for synthetic workload evidence, precision/scoping regressions and reproduction commands.

`JournalEntryMetadata.PreparerAttestation` retains the exact native cash-dividend preparer receipt,
owner scope and posting fingerprints on the immutable journal for current and frozen report proof.
The absent property is omitted from JSON so historical journal hashes remain unchanged. This
classification establishes preparer attestation only; source verification, independent approval
and financial coverage remain separate.

`LedgerLineDimensionSet` retains optional `IntercompanyAgreementId` and approved version as a pair.
Canonicalization, grouping and replay preserve the distinction between agreement revisions without
changing legacy signatures when references are absent. Agreement provenance explains a line; it
does not create paired postings, settlement or agreement-level consolidation. The durable storage
boundary validates supplied references and historical reversals. See
[intercompany agreements](../../docs/domain/intercompany-agreements.md).

`StructuredNoteAccountingTemplate` recognizes dated fair-value gains and losses in profit or loss
through the existing governed daily-valuation drafts. It converts face quantities and raw percentage
quotes through the shared lot model, applies currency minor units, and retains template/convention
evidence with its retry identity. `DailyMarkInstrumentSupport` marks only share and unit lots quoted per
unit. It refuses every other percent-of-par class, balance, notional, currency amount, commitment and CFD,
every future, and every instrument whose recorded contract size is missing or not 1 (a commodity's
`contractSize`, an option's `multiplier`) before a draft is built. A batch that leaves out holdings
excluded on the schedule says so on every draft: description, `valuation.batchCoverage` tag and evidence. Structured notes do not enter the bond coupon-accrual route.

`LedgerAccounts.ShortSaleCollateralReceivable` is the asset account for collateral the broker holds against open Reg T short sales.

Share-class redemptions round cash to the class currency's minor units (`NavPerUnitCalculator.CashForRedemption(units, nav, currency)`).

`PrivateCapitalPostingAuthority` binds frozen call plans and approved commitment revisions to
governed issuance/funding drafts. Native funding has a distinct stable receipt identity for each
partial receipt while retaining the originating installment and fund-event identity. Historical
factory calls without a receipt identity retain their previous idempotency keys. Bank evidence
must identify a positive, unvoided `CapitalCallFunding` transaction matching entity, currency,
amount and effective date; source snapshots are hashed and rechecked before posting.

`IPrivateCapitalStore` exposes durable commitment revisions, frozen call plans, and immutable posting
receipts without owning a storage engine. `PrivateCapitalAuthorityRules` validates explicit scope
and source terms; `PrivateCapitalCallPlanHash` binds the reviewed allocation while excluding later
posting observations. The commitment-to-cash workflow reuses the existing capital-call kernel and
requires source-backed opening authority instead of inferring commitments from assignments.
Call allocation uses called capital as of its notice date. The shared authority rule also walks
all posted issuance dates and approved effective-date checkpoints, so backdated calls cannot break
a future reduction and later increases cannot authorize an earlier overcall. At one effective date,
the highest approved revision owns the cap; superseded and draft terms do not constrain the timeline.

`BuiltInLedgerReportBinaryRenderer.RenderWorkbook(IReadOnlyList<LedgerReportTable>)` is the shared
dependency-free XLSX path for frozen accounting datasets. It retains all cells as text, preserving
exact decimal digits and preventing source descriptions from becoming spreadsheet formulas.

`ShortCarryDraftBuilder` and `PartnershipWaterfallDraftBuilder` wrap `ShortCarryProjector.Lines` and
`PartnershipWaterfallProjector.Project` as governed `AutomatedJournalDraft`s (kinds `ShortCarryCharged` and
`PartnershipProfitAllocated`) with deterministic input-digest idempotency keys; the Ui.Shared intake runner
proves their inputs and queues them for review. The waterfall input names the retained-earnings account it
draws on. `PartnershipInvestorAccountingProjector` is marked superseded: its fees duplicate
`FundEconomicsJournalFactory` accruals and must not be posted alongside them. `MultiCurrencyJournalProjector`
is also marked superseded: multi-currency journals post through workbench drafts whose lines carry the
functional amount with transaction currency, amount and FX rate, which `LedgerEntry` checks per leg; the
projector has no rounding line and drops dimensions. `JournalTemplateBook.Instantiate` is superseded for
posting too: recurring journals instantiate the retained template version each occurrence was claimed against,
whereas the registry resolves whichever template currently holds an id. `AutomatedJournalApproval.Approve`
and `Reject` are superseded as well: production queues each submitted approval's draft in the manual journal
workbench, which owns approval and posting, so approving and posting the aggregate too could post twice.

`PeriodCloseProjector.Project` takes a dimension-scoped `PeriodCloseInput`; production closes build it
from the retained period trial balance and post through `PeriodCloseDraftBuilder` and the workbench. There
is no in-memory-ledger overload, because the in-memory trial balance is dimension-flat and would collapse
entity and sleeve scopes into one retained-earnings line.

`LedgerSecurityKeyMigration.ResolveLegacyTickerAsync` resolves a legacy ticker-keyed account's ticker at
its first and last posting instants (`LedgerAccountPostingWindow`), not at the report instant, so a ticker
renamed since still maps to its security and a ticker reused inside the window is Ambiguous. The mapping
report uses it; with no window it falls back to the report instant (Security Master review Priority 2 step 3).

## Diagrams

See `DIA-ASSURANCE-LOOP` in the [diagram index](../../docs/source/data/diagram-index.yml).

## Recurring economic-obligation evidence (2026-11-25)

Recurring provenance can retain an independent digest of the CD daily-lot economic-obligation claim.
Recovery and lifecycle checks bind that digest to the existing occurrence; schedule/template/model
version changes cannot create a new owner for the same economic day. The optional companion is
omitted from historical evidence, preserving old Bond receipt bytes. This adds no automatic journal
submission, posting, period reopen or reinterpretation of accounting template declarations. See
[recurring journal](../../docs/domain/recurring-journal.md#declared-certificateofdeposit-accrual-profile).

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-LEDGER -->
| Roadmap item | Title |
| --- | --- |
| `W14-ATTEST-001` | Single-principal attestation for governed approvals in the single-operator envelope |
| `W4-RECON-001` | Portfolio ledger reconciliation readiness |
| `W4-RPT-001` | Governed report pack readiness |
| `W5-ACCT-001` | Accounting records and operational evidence |
| `W9-ASSET-010` | Asset Accounting Event Spine and atomic lot posting |
| `W10-MARK-001` | Fail-closed stale-mark policy and mark-age surfacing |
| `W10-JRNL-001` | Durable recurring journal schedules and draft runner |
| `W10-TAX-001` | Tax character, wash-sale, and lot-relief operator surface |
| `W10-PERF-001` | Portfolio and investor return measurement |
| `W10-CONSOL-001` | Intercompany elimination on consolidated ledger views |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-LEDGER -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Validation

```bash
dotnet build src/Meridian.Ledger/Meridian.Ledger.csproj
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~LedgerFinancialStatement|FullyQualifiedName~LedgerInventoryAccountRoleClassifier|FullyQualifiedName~StandardChartOfAccounts"
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~LedgerTaxLot|FullyQualifiedName~LedgerAverageCostWashSaleRounding|FullyQualifiedName~LedgerWashSaleActivation|FullyQualifiedName~LotBasisRelief"
```

## Change rules

Preserve balanced journals, immutable evidence, exact decimal economics and existing serialized
contracts. Add focused financial-invariant coverage for behavior changes; do not turn source-role
classification or preparer attestation into approval or posting authority.

## Related docs

- [Accounting adapter source guide](../Meridian.Storage.Accounting/README.md)
- [Account and book scopes](../../docs/domain/account-and-book-scopes.md)
- [Governed reporting operations](../../docs/operators/governed-reporting-operations.md)
- [Module map](../../docs/architecture/module-map.md)

`SecurityTradePositionEvidence` retains version-one native position deltas from the existing
`SecurityTradePosting` legs. Long quantities and outstanding short quantities have separate deltas;
exact basis changes must agree with the journal's registered carrying accounts. Native units and
multipliers are retained facts, never calculated by dividing money by a quote. Reversals negate the
retained effect sign while preserving currency and chart references. Fees and financing journals
carry no invented position units, and legacy absent evidence remains explicitly unavailable.
