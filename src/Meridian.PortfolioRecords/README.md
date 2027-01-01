---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-DESIGN-PORTFOLIO-RECORDS
path: src/Meridian.PortfolioRecords
status: active
owner_lane: Accounting and Ledger
last_reviewed: 2026-11-12
---

# src/Meridian.PortfolioRecords

Accepted full custodian snapshots retain immutable content, source/review identity and explicit
revision/supersession. `AccountBondHoldingsSource` selects account/date/knowledge-eligible authority;
empty accepted populations mean flat holdings, while conflicts or missing history block. Explicit
face/factor/inflation/quote units survive both account stores without creating lots or journals.
Current position reads in both services select the accepted full statement for the exact requested
date; superseded populations remain available through knowledge-cutoff snapshot history. When full
statements are declared, a missing or competing accepted winner blocks the current read instead of
reverting to legacy observations. Legacy-only observations keep their existing read behavior.
See [reviewed bond imports](../../docs/operators/bond-workflows.md).

Both fund-account services select evidence for the requested account and date, then call
[`AccountReconciliationChecks.BuildAccountRun`](FundAccounts/AccountReconciliationChecks.cs).
It compares the latest recorded cash balance with the bank close, checks run-derived cash against
brokerage sync, then compares position counts. Missing checks are omitted. Unverified results remain
visible. Only absolute cash and continuity variances contribute to this run's `BreakAmountTotal`.
Position-count discrepancies contribute to the number of breaks. Each service retains the run and
its results through its own store. Statement tie-outs use a separate set of checks.

`BankStatementClosingBalanceAuthority` projects complete highest-revision batches before selecting
balances or aggregating cash flows. Competing batches at the same account/header-date/revision remain
unavailable, including when their closing balances happen to agree. Currency filtering follows revision
selection so a replacement cannot leak a superseded currency's amount. Source rows remain retained.
Complete statement batches supersede transaction-feed copies only for currencies the chosen batch
retains, from its earliest observed transaction through its retained header. Competing highest-revision
batches remain unavailable when their possible spans would change an in-window feed; unrelated
currencies and windows remain usable. The caller separately fences statement knowledge by historical
as-of date; an activity-window cutoff is not a statement observation date.

Local snapshot loading upgrades an old Plaid delivery only when its complete batch and every line
match the historical connector's MD5-to-Guid identities, exact account ownership and count, absent
balances, and unique supported ASCII references. A bank label alone cannot convert a complete
statement into an editable feed. Duplicate batch identities, partial or contradictory history require review;
raw records remain retained. This mirrors guarded PostgreSQL migration 008 without changing it.

Reconciliation readers can load an exact account set through one batched retained-result query,
optionally filtering to active breaks. PostgreSQL checks strict tenant ownership for the whole
requested batch before returning any result. Readiness and workstation queues avoid querying
every historical run individually; immutable run totals and original result outcomes remain history.
Both fund-account services use `AccountReadinessAssembler` for readiness and margin issue decisions
and `AccountOperationRules` for closed/suspended-account and backfill admission. Each backend loads
its own account, sync, margin and open-break data.

## Purpose

Physical bounded-context module project for portfolio records, positions, activity, holdings,
account records, fund-account balances, account readiness, statement intake, reconciliation runs,
sync history, margin snapshots, and fund-operation ownership conformance.

## Layer responsibility

This module belongs to the Design Module layer. Keep changes within that ownership boundary and update the registry if the boundary changes.

## Key folders and files

- `Accounts/` - account query and account management service ports consumed by fund-structure,
  shared UI, and desktop/browser account-record workflows.
- `FundAccounts/` - in-memory and PostgreSQL-backed fund-account services for account snapshots,
  statement intake, account readiness, provider-link sync history, reconciliation runs, and margin
  snapshots. Shared account-operation rules normalize sync history and margin snapshots before each
  backend applies its own atomic update mechanics. A different margin snapshot cannot replace an
  existing snapshot at the same effective time. A bank statement line, balance snapshot or margin snapshot
  stated in a minor unit (`GBp`, `GBX`, `ZAr`) is refused, because readers compare currencies without regard
  to case and would count it as pounds. A line already retained that way can be sent again unchanged.
- `PrivateCapital/` - holder-side private-fund commitment register and source-reported lifecycle
  observations, including canonical CSV validation, reviewed import previews, correction history,
  and durable command receipts.

Bank-statement file imports should enter through `IFundAccountService.IngestBankStatementAsync`
after transport and CSV mapping validation; scheduled SFTP or API feed adapters should reuse that
same service boundary rather than posting ledger entries directly. Tracked feed receipts preserve
the superseded line evidence from the original delivery on replay. PostgreSQL receipts created
before frozen line evidence was added can reconstruct it only when the source delivery was itself
immutable; otherwise retrieval fails closed because its original authority cannot be proven.

Runtime hosts and one-shot commands select the same account authority through Application's
`PortfolioRecordsServiceRegistration`: PostgreSQL when fund-account persistence is configured,
otherwise the tenant-guarded local snapshot service. `IFundAccountService`,
`IAccountManagementService`, and `IAccountQueryService` share one service instance. Strict tenant
enforcement refuses unpartitioned local snapshots; explicit deployment-boundary compatibility is
required for reviewed local migration access.

Local snapshots fail startup if they are unreadable, malformed, use an unsupported format, or
contain missing or duplicate account records. The error is logged and the original file remains
unchanged. Restore a known-good snapshot or repair the retained file before restarting; only a
missing file initializes a new empty local store.

## Important workflows

Use this README to understand the module before editing source files. Update the registry when validation, roadmap links, diagrams, or ownership changes.

`PrivateCapitalRecordService` retains a holder entity's investment in an explicit
`PrivateFundInterest` Security Master identity and commitment currency. These are source-reported
asset observations: commitment, called capital, unfunded commitment, cumulative distributions and
NAV, with separate observation and NAV valuation dates. They are distinct from the issuer-side
commitment revisions and approved capital-call capacity in `Meridian.FinancialOperations` and
`Meridian.Ledger`. Accepting an observation does not issue a call, reserve capacity, move cash,
post a journal or add NAV to the consolidated family balance sheet. Different currencies remain
separate; distributions and NAV remain distinct values.

Manual entry and canonical CSV use one preview/accept service. Exact decimal text is checked
without rounding; blank amounts remain unavailable rather than zero, and source-reported called
and unfunded values are not forced into an inferred roll-forward. The host validates authorized
holder/security identities and the exact retained Evidence Vault document, content hash, source
bytes and tenant/company scope. The durable preview retains original inputs alongside normalized
rows. Acceptance rechecks source access and correction heads before atomically appending the
whole batch and its replay receipt. An explicit superseded observation and rationale are required
for corrections; competing stale corrections are refused and original records stay available.
`InspectImportAsync` exposes retained source inputs, preview and receipt after restart.

`PrivateAssetValuationService` keeps dated private asset values in the same append-only partition. It retains the
document through `IPrivateAssetValuationDocuments` before the row, and re-checks the current document on every read.

`AddPrivateCapitalRecords` selects the existing Fund Accounts PostgreSQL connection when configured,
otherwise a durable local store partitioned by authenticated tenant and company. These stores are
owned by `Meridian.Storage`; their guarantees and migration are described in its README.

Statement ingestion validates every line's account and batch identity before writing; custodian
lines must also match the batch's as-of date. Invalid line collections cannot partially persist a
batch. PostgreSQL account creation is insert-only so concurrent requests cannot overwrite an
existing account, and account mutations require an existing account. Balance snapshots retain
the owning account's fund identity. A bank balance is filed under the UTC date it was read;
`ProviderBalanceAt` keeps the bank's own time for display and never decides which balance is latest.

Cash continuity compares independent run and brokerage snapshots in the same currency. If only
foreign-currency sync evidence exists, the check remains `Unverified`. Readiness includes
inactive or unavailable account status, incomplete sync status, and degraded provider-link state
so these records cannot appear ready solely because a balance exists.

Correlated margin corrections retain the existing snapshot ID when effective time changes.
Corrections onto another snapshot's effective time are rejected without replacing either record.

Sync-history correlations deduplicate atomically within account and capability using a PostgreSQL
unique index/upsert. Concurrent or delayed retries return the retained identity and cannot regress
a successful or completed attempt to a weaker outcome. Existing duplicate rows remain retained with
supersession links and no longer count as current attempts.

Reconciliation results retain their original outcome and durable replacement/resolution links.
Verified reruns supersede only the same account, date, category and stable check identity; missing
evidence never clears a break. Delayed older runs cannot supersede newer observations, and equal-time
authority stays unresolved. Readiness, shared workspace summaries and break queues count the same
active-result state. New migrations backfill unambiguous historical replacements; local snapshots
restore the same lifecycle from retained observations.

Bank closing balances use statement date, explicit revision and source row sequence. Corrected
revisions and original rows remain retained; ingestion time and GUID ordering cannot choose financial
authority. Ambiguous legacy rows remain unverified until an exact reimport supplies their
source sequence, which both stores then retain. Read cancellation is not uniform across all ports.
Both stores refuse a bank statement revision with no lines: authority is selected from retained
lines, so an empty higher revision would otherwise leave the lower revision authoritative.

## Diagrams

`DIA-ASSURANCE-LOOP`

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-DESIGN-PORTFOLIO-RECORDS -->
| Roadmap item | Title |
| --- | --- |
| `W4-RECON-001` | Portfolio ledger reconciliation readiness |
| `W5-ACCT-001` | Accounting records and operational evidence |
| `W5-MASSET-001` | Multi-asset operational coverage proof lane |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-DESIGN-PORTFOLIO-RECORDS -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Validation

```bash
dotnet build src/Meridian.PortfolioRecords/Meridian.PortfolioRecords.csproj /p:EnableWindowsTargeting=true
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~PortfolioRecords|FullyQualifiedName~FundAccountEndpointAuthorizationTests" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~PostgresFundAccountStore" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~PrivateCapitalRecord&Category!=Integration" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~PostgresPrivateCapitalRecordStoreTests" /p:EnableWindowsTargeting=true /p:NodeReuse=false
```

## Optional conditional sections

Add only the sections that apply to this module:

- `### Plans and roadmap`
- `### End-user value`
- `### Benchmarks and performance`
- `### Operational evidence`
- `### Security and credentials`
- `### API and contract notes`
- `### Migration and archive notes`

## Change rules

Preserve the module boundary declared in `docs/source/data/source-modules.yml` and update the nearest docs when behavior or workflow semantics change.

## Related docs

- `docs/source/README.md`
- `docs/source/generated/source-module-index.md`
- `docs/architecture/module-map.md`
