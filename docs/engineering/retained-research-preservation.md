# Preserving research inputs after a working set retires

**Review scope** — Deep Review, Level 2. The clean checkout on `work` at `86a1689f20` lagged the remote.
A clean shallow checkout fetched `origin/main` at `774d9152be34244dfeb1d1e41bea5332f87a3ba7`.
The implementation branch is `codex/retain-sealed-inputs`. Findings concern source and isolated
examples only. No installation, real account, retention schedule or provider agreement was inspected.

## Decision

| Priority | Audience | Decision |
|---|---|---|
| 1 | INV, OPS | Keep earlier files that retained backtests depend on after a seal retires. |
| 2 | INV, GOV | Resolve Builder records through the same register and report contradictory or missing evidence. |
| 3 | OPS | Next, check existing retrieval destinations before declaring an archive available. |
| 4 | ACCT | Trace a superseded close price to the exact report revision. |
| 5 | OPS | Reconcile external tier coverage with recovery drills. |
| 6 | GOV | Inventory unresolved research references by source and failure reason. |

This evidence and governance review follows the decision-record and data-integrity priorities in
the design charter §0.12. Roadmap item `W1-DATA-RETAIN-001` remains in progress. The earlier
[retention review](market-data-retention-review.md) identified the carried-in history gap.
A single expired file can invalidate a recorded result. Both sources already participate in host
checks, so the change has less operational cost than introducing a graph store. Archive conflicts
are next because the retrieval service refuses overwrite but can still mislead its caller.
Report tracing needs broader scoped joins and accounting tests. External tiers require deployment
evidence. Aggregate diagnostics can wait until these distinctions are stable.

Recent work includes gzip pair checks (#4926), retained strategy results (#5003), migration
receipt checks (#5062, #5067) and isolated restore checks (#5085, #5088). At orientation, #5126
concerned provider revisions, #5097 replay performance and #4936 strategy monitoring. None
supplied this preservation link. The PR records project overlaps at publication.

## Contract and acceptance

A seal ID names one historical selection. Its dataset digest binds layout, paths, lengths,
partition digests and applicable download evidence. A run ID or Builder definition and evidence ID
names an independent result. Equal digests do not merge records. A file is a representation.
A tier change may preserve a logical partition while breaking a path-bound replay.

1. Storage owns schema 1 manifests and the continuity checkpoint. A seal progresses from active
   to retired only through the existing authorized action. Keep both states readable. Retirement
   ends replay authorization and the active seal's own protection.
2. Read the strategy journal and Builder evidence separately. Keep request, universe, training and
   warm-up ranges intact. Collect referenced IDs and any recorded identities per scan. Consult the
   verified working-set listing once per source with references. Match the exact ID and layout,
   including retired manifests. Check the digest when recorded. An older ID-only result establishes
   a preservation requirement but cannot attest the exact bytes read.
3. Add one `retained-working-set:<id>` per distinct seal per source. Include all its symbols and
   event types through the seal end, starting at the earlier of the first sealed partition or
   selection start. This conservative range can protect unused days, symbols and rotations.
   `FileResearchWorkingSetStore.Select` includes the last partition before the requested window
   per symbol, event and source. It may contain multiple sessions. Keep this protection separate
   from price attribution in `ResearchUsingPriceService`, which recognizes run and study IDs.
4. A missing root or seal, conflicting identity, unreadable register, unsupported schema or
   incompatible layout prevents a complete assessment. Treat missing request scope on a retained
   result as unknown. The preview must show blocked coverage even for unrelated candidates.
   A valid separate reference must keep earlier inputs after restart. Unrelated data must still
   follow existing policy when coverage is complete.
5. Scans read evidence only. `MarketDataDispositionAssessor` reports references and coverage
   through `StorageLifecycleEndpoints` and includes them in its basis fingerprint. An operator
   what-if cannot authorize execution. Existing hold checks, evidence lock, refresh, authorized
   maintenance and receipts remain responsible for enforcement. Re-read after interruption.
   The new scan creates no receipt or durable state and grants no permissions.

No automatic repair, policy or hold changes, new export, migration, new physical copy, broader
tier-move interlock or replay permission. An intact register does not verify current partition
bytes. Use working-set verification separately. Retain the journal, manifests, membership files
and checkpoints together. A host missing every trace of a history cannot infer its prior existence.
A snapshot taken without the enforcement lock can age immediately. The existing sources cannot
attest to every external study, separate sweep experiment, report or manual dependency.

## Population inventory at the baseline

Source observations require provenance and revision context. Owner records and retained results
require stable evidence. Derived views require their input checkpoints and method. Treat caches as
replaceable only after verifying an owner can rebuild them. No common age threshold follows.

### Financial owners and historical evidence

Paths below are relative to `src/Meridian.Storage/` unless prefixed with `src/`. The named read and write paths establish what each owner can attest. They do not establish a deployed retention period. For each row, separate cold archival, point-in-time disaster recovery and automatic protection by other owners remain **unverified** unless specified. Preserve authoritative records, source evidence and referenced inputs within their original access scope. A rebuildable view can still carry unique lineage. No disposal or redistribution permission follows from this inventory.

| Population and owner | Representation, creation and discovery | Historical dependency and validation |
|---|---|---|
| Instrument identity and terms · Security Master | `SecurityMaster/PostgresSecurityMasterEventStore.cs` appends by security ID and expected version. Load by ID or sequence. `ISecurityIdentifierHistoryStore.cs` offers recorded-as-of lookup separately from identifier validity dates. | Pricing, positions and contractual cash flows need identity and effective terms. Migration 062 captures opening identifier rows with earlier history unknown. Preserve recorded revisions and event streams across projection rebuilds. |
| Corporate actions · Security Master and case operations | Same PostgreSQL event store distinguishes `LoadCorporateActionsAsync` and `LoadCorporateActionRevisionsAsync`, validates successors against economic identity. `SecurityMaster/PostgresCorporateActionOperationsStore.Cases.cs` lists cases, adds evidence and resolves conflicts. | Keep declarations, conflicts and decisions alongside revisions for entitlements and postings. A revised event alone does not explain a posted dividend. |
| Selected valuations · Security Master pricing | `SecurityMaster/PostgresSecurityMasterPricingStore.ClosePrices.cs` retains account, book and valuation-date snapshots with approvals. `GetClosePriceSetAsync` retrieves a specific set. | Each supplied selection must match the retained account receipt exactly. Corrections name the contiguous predecessor with identical security coverage. Keep both for historical close comparisons. |
| Economic observations · research data acquisition | `Backfill/FileFredEconomicDatasetStore.cs` publishes create-only JSON under `research/fred-datasets` with source pages and normalization policy. Retrieve by tenant, company and receipt digest. | Reads check digest, scope and schema. Versions 1 and 2 are recognized, with connector binding required for v2. A fresh series pull can differ from the retained vintage. |
| External transactions and bank activity · Fund Accounts | `FundAccounts/PostgresFundAccountStore.TransactionRevisions.cs` appends immutable evidence and advances the current pointer in the feed transaction. `CurrentAsync` joins on source key and revision. `PostgresFundAccountStore.BankReconciliation.cs` reads by statement scope and digest. | Source identity, account binding and revision order are checked. Preserve originals and corrected observations with statement lines. `PostgresFundAccountStore.Recovery.cs` supports scoped response replay with run checks. |
| Reconciliation imports · reconciliation owner | `Reconciliation/PostgresFinancialImportStore.cs` replaces the account journal head only at an expected revision. Separate account/digest evidence supports `EvidenceAsync`. | Reads verify content. A head revision counter alone cannot supply every earlier journal. Preserve evidence and the decisions referencing it, even after breaks close. |
| Journals and periods · Ledger | `Ledger/ILedgerJournalStore.cs` and `Ledger/PostgresLedgerJournalStore.cs` append entries, query periods and aggregates, and version period saves. | Balances, lots and reports depend on postings and corrections. Distinguish recording time from commit visibility via `ProvesCommitVisibility`. Require caller scope before exposing cross-book results. |
| Lots and book positions · Ledger and Asset Operations | `Ledger/PostgresLedgerJournalStore.HistoricalTaxLots.cs` projects dated mutations by book, security and position. `AssetOperations/IInstrumentPositionProjectionStore.cs` supports upsert and as-of reads. Migration `AssetOperations/Migrations/007_position_projection_lineage_history.sql` rejects conflicting run lineage. | `ListOpenTaxLotsByAssetScopeAsync` restates quantity with current basis. See `ILedgerJournalStore.ListTaxLotStatesAsOfAsync` for historical state. Position projections are rebuildable, with lineage needed to explain them. |
| Cash ladder · portfolio read model | `src/Meridian.Ui.Shared/Services/PortfolioLedgerCashBalanceProvider.cs` derives balances from actual project-ledger asset accounts, excluding scenario views. | Retain postings, account and currency context. Values round to four places and unscoped cash assumes USD. An absent ledger yields an empty result, insufficient evidence of zero cash. |
| Financing contracts · Direct Lending | `DirectLending/PostgresDirectLendingStateStore.cs` saves loan state and checks duplicate commands. `GetHistoryAsync` reads loan event lineage alongside terms, drawdown, servicing and accrual projections. | Retain versioned terms, servicing changes and journal links for cash-flow and accrual reconstruction. The latest projection alone cannot establish past economics. |
| Fiscal close · Ledger | `Ledger/PostgresLedgerJournalStore.FiscalYearClose.cs` finalizes under a book lock with tenant controller authority and reviewed plan hash. Read receipts by book and fiscal year. | Read checks retained scope and integrity. Keep supersession links, underlying periods and transfer journals to explain later corrections. |
| Reconciliation certification · Reporting | `Reporting/PostgresReportingReconciliationEvidenceStore.cs` appends and retrieves exact receipts. `src/Meridian.Reporting/ReportingReconciliationEvidenceContracts.cs` binds book, period, basis, as-of date, checkpoints, evidence IDs and breaks. | Verify key, payload and receipt hashes against source scope. A valid legacy hash can lack the currently required item-level break evidence. |
| Rendered reports · Reporting | `Reporting/PostgresReportingArtifactCatalog.cs` stores immutable tenant packages and artifacts with series revision, access scope, certified snapshot and manifest. `Reporting/PostgresReportingArtifactStore.cs` stores bytes by tenant and SHA-256 in `reporting_artifact_blobs`. | `src/Meridian.Ui.Shared/Services/ReportingArtifactVaultService.cs` verifies reads and records audit evidence. Shared bytes can support distinct governed records. Preserve each logical binding and its upstream checkpoints. |
| Sealed research inputs · storage lifecycle | `Lifecycle/FileResearchWorkingSetStore.cs` atomically seals schema 1 JSON in `_lifecycle/research-working-sets` after hashing partitions. List and verify by working-set identity. Retirement keeps the manifest and ends that set's protection. | Dataset identity binds layout, relative paths, sizes, hashes and applicable adjustment evidence. Weekday coverage measures partition presence. `ResearchWorkingSetMarketDataDependencySource.cs` covers active scopes and reports incomplete listings or incompatible layouts as unavailable. |
| Strategy definitions and retained studies · Strategy Builder | In `src/Meridian.Backtesting/StrategyBuilder/`, `StrategyDefinitionStore.cs` atomically replaces tenant/company JSON at the expected revision. `StrategyBuilderEvidenceStore.cs` separately retains write-once theses, studies and reruns, including definition snapshots. | Definition deletion leaves evidence. Snapshot hash mismatch invalidates evidence. `StrategyBuilderResearchMarketDataDependencySource.cs` scans these independently of strategy runs, widening incomplete instrument scopes and refusing unreadable history. |
| Backtests · strategy run history | `src/Meridian.Strategies/Storage/StrategyRunStore.cs` projects append-only operational case history. `Operations/FileOperationalCaseHistoryStore.cs` checks chain continuity. `src/Meridian.Ui.Shared/Services/RetainedBacktestMarketDataDependencySource.cs` checks the journal root. | Retained request symbols or actual universe and dates include warm-up. Unfinished backtests protect all data. A finished run without retained results offers no such protection. Scope overlap cannot establish exact data revision or successful replay. |
| Execution evidence · Execution | Under `src/Meridian.Execution/Services/`, `JsonlFilePaperSessionStore.cs` replaces session metadata and appends orders, fills, acknowledgements and settlements alongside journal receipts. `FileBrokerageOrderRecoveryStore.cs` separately persists gateway dispatch identity before dispatch. | Retain fill claims and acknowledgements together for restart. Paper storage assumes one writing process per base directory. Broker startup rejects foreign or unreadable evidence. |

**Boundaries.** `Lifecycle/MarketDataDependencyCoverage.cs` requires host working-set and strategy-history scans. `MarketDataDispositionAssessor.cs` also guards detected Strategy Builder history and active research. Their successful scans cannot attest every report, journal, valuation or external consumer. `SecurityMaster/IDataVendorEntitlementStore.cs` exposes expiry checks, while `Lifecycle/ResearchWorkingSet.cs` explicitly records usage rights as `NotEstablished`. A valid entitlement cannot by itself establish archival or export rights.

Existing test anchors under `tests/Meridian.Tests/` include `SecurityMaster/PostgresSecurityMasterClosePriceTests.cs`, `Storage/HistoricalTaxLotQuantityTests.cs`, `Storage/FiscalYearClosePlanPostgresTests.cs`, `Storage/FundAccounts/PostgresFinancialSyncRecoveryTests.cs`, `Ui/ReportingArtifactVaultServiceTests.cs` and `Storage/Lifecycle/StrategyBuilderResearchDependencyTests.cs`. These are source references. Execution results are reported separately.

### Physical storage, controls and recovery

This inventory describes the reviewed baseline. Unqualified source paths here start under `src/Meridian.Storage/`. Test class names identify existing coverage. See the validation record for actual runs. Durable root and database records share the recovery unit below. No separate disposal period or ordinary archive reader was established except where noted.

| Population and authority | Creation, representation and discovery | History, access, limits and test anchors |
|---|---|---|
| Provider integration evidence | `Integrations/FileProviderIntegrationManifestStore.Provenance.cs` binds retained raw payloads and run identities to manifest versions. Replay must distinguish original mapping from a later mapping. | Preserve source bytes and exact digest under provider restrictions. Legacy unverified evidence may persist. Universal wire capture remains unverified. See `FileProviderIntegrationManifestStoreTests.Provenance.cs`. |
| Normalized events and historical bars, market data host | `src/Meridian.Application/Pipeline/EventPipeline.cs` and `Backfill/BackfillCoordinator.cs` in that project feed storage. `Sinks/JsonlStorageSink.cs` appends partitioned events. `Services/StorageCatalogService.cs` indexes snapshots in `_catalog`. | Research and marks depend on sequence, source, time and adjustment basis. Keep adjusted and raw prices distinguishable. A catalog miss cannot establish absence. Host retention below applies to eligible JSONL. See `JsonlAppendStreamTests`, `StorageCatalogServiceTests`. |
| Cross-checked prices, valuation inputs | `src/Meridian.DataIntegration/Monitoring/DataQuality/CrossProviderComparisonService.cs` compares observations. `src/Meridian.Application/Accounting/CrossCheckedMarkPriceSource.cs` grades a primary mark. | Retain sources, session, tolerance and disagreement with decisions. A second opinion cannot replace the original. Durable history of every comparison unverified. See `CrossCheckedMarkPriceSourceTests`. |
| Economic vintages and shared report bytes, separate owners | `Backfill/FileFredEconomicDatasetStore.cs` publishes create-only receipts with original pages in `research/fred-datasets` scoped by tenant and company. `Reporting/PostgresReportingArtifactStore.cs` verifies tenant content on conflict and read. | FRED v2 binds connector revision. Preserve older receipts for as-of research. A digest identifies content within scope. It confers neither cross-tenant access nor permission to collect unreferenced blobs. See `FredEconomicDatasetStoreTests`, `ReportingArtifactStoreTests`. |
| Sealed research inputs, research owner | `Lifecycle/FileResearchWorkingSetStore.cs` seals a bounded selection, records layout and hashes, and retains retired manifests. `ListAsync` checks the register checkpoint. `VerifyScopeAsync` reads selected physical files. | A manifest ID, dataset digest and physical path serve different roles. Changed or unreadable inputs impair replay. Unknown schemas fail. Keep original sealed files available. See `ResearchWorkingSetTests`, `ResearchWorkingSetTierMigrationTests`. |
| Columnar parts and WAL, storage pipeline | `Sinks/ParquetStorageSink.Compaction.cs` retries part merges, adopts old parts and quarantines unreadable input. `Archival/WriteAheadLog.Archive.cs` manages archived log segments separately. | Check daily reader visibility after interruption. A durable part need not be in the daily file yet. WAL segment expiry is independent of preservation of financial records. See `ParquetStorageSinkTests`, `WriteAheadLogArchiveRetentionTests`. |
| Runtime diagnostics and settings, host owner | `src/Meridian.Core/Logging/LoggingSetup.cs` rolls at 16 MiB, retaining 30 files per sink. `src/Meridian.Application/Http/ConfigurationRevisionJournal.cs` associates revisions and collector acknowledgement with saves. | Restrict logs and secrets. Rotation loses history. A written setting alone cannot prove activation. Protect files outside the root separately. See `LoggingSetupTests`, `ConfigStoreTests`. |
| Rebuildable instrument projection | `SecurityMaster/SecurityMasterProjectionCache.cs` swaps process snapshots and applies versioned updates over durable projections. | Rewarm from the owner. Cache eviction cannot erase instrument terms or relax read permissions. See `SecurityMasterProjectionCacheTests`. |

**Controls and interfaces.** `Lifecycle/MarketDataDependencyCoverage.ForHost` requires working sets and strategy history. `MarketDataDispositionAssessor.CaptureBasisAsync` additionally blocks missing Builder coverage when its history exists or cannot be inspected, and checks active readers. These are bounded sources. They cannot attest to every report or external dependency. `Maintenance/MarketDataRetentionSweep.cs` applies guarded checks to age, capacity and orphan candidates. Holds require explicit release. Preserve `_lifecycle`, operations history and root continuity checkpoints together. Losing all copies can defeat rollback detection. See `HostRetentionCoverageTests` and `OrphanCleanupDispositionTests`.

`src/Meridian.Ui.Shared/Endpoints/StorageLifecycleEndpoints.cs` permits diagnostics or storage managers to inspect usage, archive checks, previews and receipts. Hold changes and retrieval require storage management. The browser uses `src/Meridian.Ui/dashboard/src/screens/data-operations-retention-safety.tsx`. At this baseline `src/Meridian.Wpf/Services/RetentionAssuranceService.cs` delegates scoped execution to the host. `Maintenance/MarketDataScopedRetention.cs` requires host days and binds a selection to the actor and expiry. This supersedes older descriptions of desktop deletion. `src/Meridian.Application/Commands/SymbolCommands.cs` lists archived symbols. Equivalent enforcement via CLI or `src/Meridian.Mcp/Tools/OperationsTools.cs` was unverified.

**Copies and access.** `Lifecycle/StorageUsageReport.cs` groups file lengths across configured tiers, truncating at two million files. Additional copy bytes do not prove equality or reclaimable space. `Services/TierMigrationService.cs` records verified moves before source removal. `Lifecycle/MarketDataTierTransition.cs` binds logical path and decompressed digest. Check both copies after interruption. `Lifecycle/MarketDataArchiveRetrieval.cs` checks the expected receipt, preserves the archive and refuses overwrite. At baseline `AssessAsync` labels an existing destination available without checking its bytes. See `MarketDataTierLifecycleTests` and `MarketDataArchiveRetrievalTests`. Neither byte verification nor `Export/AnalysisExportService.UsageRights.cs` establishes blanket provider rights.

**Disaster recovery.** `docs/operators/failover-and-recovery.md` and `build/scripts/recovery/invoke-production-recovery.ps1` pair the dedicated PostgreSQL dump and data-root ZIP under an authenticated manifest. Keep keys separate. Check external tier paths independently. `src/Meridian.Application/Services/RestoreCheckStatusReader.cs` reads the drill result. A passing drill does not establish continued historical query access or equality of financial totals.

## Lifecycle matrix

Status describes the reviewed implementation before this change. Partial means the cited path
has limits, not that every domain lacks a control. The inventory above supplies the owner paths.

| Stage | Status and boundary |
|---|---|
| 1 Acquire | Implemented for events and provider backfill. Universal raw capture unverified. |
| 2 Identify | Partial. Source manifests and dataset digests do not bind every external input. |
| 3 Validate semantics | Partial. Price selection and reconciliation have owner checks. File hashes cannot attest basis. |
| 4 Accept | Implemented through versioned owner writes and journal posting. |
| 5 Discover | Partial. Separate working-set listings, strategy histories and reporting catalogs. |
| 6 Store and index | Implemented for files, checkpoints, event streams and scoped PostgreSQL records. |
| 7 Serve | Implemented via owner APIs. Client parity partial. |
| 8 Derive | Implemented for runs, reports and financial projections. |
| 9 Record dependencies | Partial. Seal references exist. Resolution after retirement was missing from both scans. |
| 10 Correct | Implemented in selected price and transaction histories. General revision navigation partial. |
| 11 Evaluate policy | Implemented for host market retention. Global requirements unverified. |
| 12 Protect | Partial. Holds and active seals protect scope. This batch closes the retired-input gap. |
| 13 Preview | Implemented for host disposition and archive retrieval. |
| 14 Authorize and act | Implemented for scoped host operations. No universal disposition authority. |
| 15 Check integrity | Partial. Manifest and receipt checks do not establish financial completeness. |
| 16 Retrieve | Partial. Tier retrieval and database recovery have different scopes. |
| 17 Preserve decisions | Partial. Disposition receipts and audit history depend on surviving storage. |

## Scenario review

These are acceptance conditions, not claims of execution. Changes to stored evidence require
Level 2 review at minimum. Destructive recovery, live deletion and rights changes require separate
authority and higher-risk review where applicable. Only synthetic roots may be modified in tests.

| Challenge and owner | Baseline risk | Required result |
|---|---|---|
| Earlier partition, strategy history | Run dates exclude a prior file when its seal retires | Preserve the original decimal payload across restart. Do not reactivate the seal. |
| Two Builder studies, same seal | Separate training periods can miss the same earlier file | Keep both studies and one additional seal reference per scan. |
| Missing manifest, Storage | A retained ID may be the only surviving evidence | Block even unrelated disposal and identify incomplete coverage. |
| Earlier Builder schema, research | ID without a digest cannot prove the input bytes | Protect by ID only. Never infer verified replay. |
| Changed layout, Storage | A different parser can assign the wrong symbol | Reject complete coverage even if the retired manifest hashes correctly. |
| New dependency after preview, maintenance | A stale selection could remove an input | Refresh the basis under the existing guard and refuse the protected file. |
| Unknown host policy, operator | A local period can imply a false enforcement promise | Label the proposal. Reject scoped execution without applicable host policy. |
| Hold overlaps age threshold, Storage | A closed period may still have open review | Preserve regardless of age until authorized release. |
| Same report bytes, Reporting | Physical sharing can conceal separate obligations | Verify each scoped binding independently. Preserve the surviving logical report. |
| Superseded price, accounting | Latest values can change reported net assets | Resolve the original certified checkpoint or state it is unavailable. |
| Interrupted transfer, tier service | Unverified copy cannot prove recovery | Keep source until durable verification. Check the receipt before retrieval. |
| Existing destination, archive service | Presence can mask damaged or revised rows | Require a matching digest before claiming equality. Never overwrite. Deferred. |
| Provider terms unknown, export owner | An internal seal could be mistaken for permission | Do not grant new display, redistribution or retention rights. |
| Unreferenced physical file, cleanup owner | A partial scan can miss a financial user | An absent reference alone gives no authorization. Preserve unidentified scope. |
| Cleared projection, Security Master | A stale cache can obscure corrected terms | Reload from owner events at the right version. Preserve all events. |

## Opportunity portfolio

The inventory maps each owner to its supporting implementation. The first six are ranked.
Each row describes the smallest useful slice. Effort estimates cover build and ongoing upkeep
respectively. S means a local change, M spans services or owners, L requires operational rollout.
All proposals inherit existing account, tenant and role restrictions. Keep evidence on host,
withhold raw data and paths from general diagnostics and infer no licensing rights. A missing
dependency source must remain visible. Unmeasured savings cannot justify disposal.

| # and beneficiary | Owner, problem and smallest change | Accept only if / reject when | Effort |
|---|---|---|---|
| 1 INV | Strategy history loses carry-in protection. Resolve request and result against seal ID, digest and layout. | Earlier files survive retirement. Reject mismatched IDs. | M/S |
| 2 GOV | Builder study windows omit sealed inputs. Reuse #1 with assumptions and result-specific digests. | Keep legacy references. Reject false completeness after manifest loss. | S/S |
| 3 OPS | Archive retrieval trusts destination existence. Compare decompressed bytes with transition digest. | Distinguish matching, conflicting and unreadable. Reject overwrite. | M/S |
| 4 ACCT | Reporting may depend on an older selection. Join one certified snapshot to price revision and basis. | Show exact prior selection or unresolved. Never substitute latest. | M/M |
| 5 OPS | Recovery ZIP may exclude external tiers. Compare tier IDs with backup coverage. | Report uncovered roots. Reject a blanket recovery claim. | M/M |
| 6 GOV | A failed reference can obscure others. Group unresolved seals by authority and reason. | Totals reconcile to scan. Reject cross-company names. | S/S |
| 7 INV | Standalone sweep experiments have a separate store. Inspect dataset pins by experiment ID. | Report missing experiment coverage. Reject inferred equivalence to Builder evidence. | M/M |
| 8 INV | Corporate actions sit outside the seal. Record owner version with one backtest. | Distinguish later splits. Reject replay certification from file hash alone. | M/M |
| 9 ACCT | Historical lot basis can be confused with current cost. Label as-of reads with basis version. | Compare a wash sale correction. Reject undated basis. | S/S |
| 10 OPS | Tier copy estimates count file lengths. Verify one candidate pair before estimating duplication. | Show compressed lengths and byte equality separately. Reject automatic pruning. | M/S |
| 11 GOV | Reporting blobs may lack bindings. Reconcile tenant catalog IDs with blob digests. | Classify absent and unreachable separately. Reject cross-tenant joins or deletion. | M/M |
| 12 ACCT | Close reconstruction spans stores. Verify one period's journal checkpoint and receipt after restore. | Totals, currency and scope match. Reject mixed recovery points. | L/M |
| 13 INV | Provider remaps affect observations. Compare two mapping versions against one retained input. | Show lineage and revision. Reject replacement of raw evidence. | M/S |
| 14 OPS | Hold pressure is hard to size. Aggregate blocked lengths by reason from one preview. | Count overlaps once. Reject implied release dates. | S/S |
| 15 GOV | Export assessment depends on stated use. Surface unknown uses in a restricted review queue. | Unknown stays unknown. Reject new distribution grants. | M/M |
| 16 OPS | Usage reports can truncate. Add scan progress by tier and sampling boundary. | Show partial totals. Reject extrapolated billed storage. | S/S |
| 17 INV | Weekday counts miss exchange closures. Compare a named calendar version to seal gaps. | Distinguish holidays from absent files. Reject tick completeness claims. | M/M |
| 18 ACCT | Reconciliation history may lose break details. Check evidence schema against case revision. | Preserve old receipt and show unsupported detail. Reject silent upgrade. | M/S |
| 19 OPS | Historical schema drift can prevent retrieval. Dry-read one package with the installed reader. | Report version and exact refusal. Reject in-place conversion. | M/M |
| 20 GOV | Failed cleanup can leave unmatched intents. Pair receipt IDs with outcomes at startup. | Surface unknown outcome. Reject automatic retry. | M/S |
| 21 OPS | Growth attribution needs history. Compare two complete usage snapshots by class. | Report scope changes. Reject growth rates across incompatible scans. | M/M |
| 22 ACCT | Financing amendments affect schedules. Bind one accrual calculation to exact loan terms. | Recompute dated interest. Reject current terms as a fallback. | M/M |
| 23 INV | Revised economic series affect factor runs. Join one run to its FRED vintage receipt. | Recover the vintage or mark unavailable. Reject latest substitution. | M/S |
| 24 OPS | Projection eviction can mask missing history. Check owner version before and after rebuild. | Same version produces equivalent positions. Reject eviction as financial disposal. | S/S |

## Follow-through

For the next batch, extend `MarketDataArchiveRetrieval.AssessAsync` and its existing preview
consumer. First test an exact copy, equal-length corruption, a legitimate newer destination,
a missing transition and a denied read. Then recheck on retrieval under the existing lock.
Keep both copies on conflict. Compare retrieved decimal amounts and ordering separately from
digest checks. Treat archival access as distinct from the right to start a retired replay.

Defer a universal registry, independent backup engine and automatic deduplication. They would
duplicate owners and introduce synchronization or deletion risk before reference completeness,
rights and verified recovery have been established.
