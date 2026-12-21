# Financial information lifecycle review

Reviewed 2026-12-14 at `ae832f2b5d33f6c5bb0e33c1058e87ee0bf6a65e` on `origin/main`.
The assigned checkout was clean on `work` at `86a1689f20`. The implementation branch
`codex/financial-evidence-health` starts at the fetched main commit. This is a source review
and synthetic verification plan. No production holdings, provider agreements or deployment
settings were inspected.

## Decision

A preservation hold could appear effective in the workstation while a writer deleted the same
file under capacity pressure. That conflict made protection of host-managed market partitions
more urgent than a new catalog. Keep the existing registers, partition parser, receipt log,
operator routes and financial owners. Extend the guard to both automatic triggers, require the
two known host authorities and bind the last check to the intended bytes under the writer lock.
See the [operating contract](../architecture/storage-design.md#2a-dependency-aware-market-data-disposal-implemented).

This advances the in-progress `W1-DATA-RETAIN-001` without closing its acceptance criteria.
Prior work includes retention scope hardening in `e2f1580b4a`, operator enforcement in
`bcb27b5f0c` and receipt durability in `14bd586258`. Concurrent proposals #4222 and #4221
address archive retrieval and browser working sets respectively. Neither is assumed available.
The independent storage, research and finance passes below describe the **baseline**, including
limitations superseded by this change. Each scenario is an acceptance challenge, not a claim
that it was executed. Module paths, symbols and tests anchor the findings.

## Ranked implementation priorities

Ranking weighs potential irreversible loss first, likelihood of the path executing unattended
second, and ability to verify a bounded correction third. The estimates below are relative to
existing infrastructure. No storage cost or production incident rate was measured.

| Rank | Opportunity | Decision and tradeoff |
| --- | --- | --- |
| 1 | S1, writer bypass | Implement. Automatic pressure recurs without review. More data may remain on disk. |
| 2 | S2, absent dependency authority | Implement. A successful manifest scan alone cannot rule out a retained backtest. |
| 3 | S3, changed evidence during disposal | Implement writer exclusion, serialized sweeps, durable intent and refreshed verification. Defer a transaction across independent record owners. |
| 4 | R1, changed historical layout | Implement refusal for incompatible active seals. Other mixed layouts still need explicit historical metadata. |
| 5 | S4, desktop cleanup | Next. Bind a requested local subset and host root to one authorized operation. A broad host sweep would widen scope. |
| 6 | F4, historical portfolio paths | Reproduce the generic tier movement risk in isolation and fence fixed-path readers before broadening archive automation. |
| 7 | F11, retained report health | Verify complete authorized package membership and bytes. Catalog enumeration alone cannot attest historical reconstruction. |

## Operating model and lifecycle matrix

Financial meaning belongs to the domain that accepted a record. A provider value is an
observation with a source and time. A corrected value needs its own evidence. A journal,
approved report or strategy revision can continue to depend on an earlier observation. A file
path locates a representation. A working-set ID identifies a particular seal, its dataset
digest describes the selected layout and bytes, and a strategy run ID identifies the consumer.
Neither byte equality nor age establishes financial equivalence or disposal authority.

| Stage | Baseline | Evidence and boundary |
| --- | --- | --- |
| 1 Acquire | Implemented | Provider ingestion and backfill write events through the pipeline. |
| 2 Identify | Partial | Storage paths encode scope. Sealed selections bind hashes. No universal economic identity across all file layouts. |
| 3 Validate | Partial | Domain validation and cross-provider comparisons apply to specific flows. Checksums alone establish no valuation basis. |
| 4 Accept | Implemented by owner | Ledger posting, governed reporting and strategy recording have separate controls. |
| 5 Discover | Partial | Catalog and historical query readers cover different populations. A stored file may not be discoverable. |
| 6 Persist and index | Implemented by store | JSONL, WAL, manifests and PG persistence coexist. Catalog coverage can lag files. |
| 7 Access | Partial | Access rules vary by owner. Host diagnostics and management permissions differ. |
| 8 Derive | Implemented | Reports, projections, strategy artifacts and sealed inputs have bounded scopes. |
| 9 Bind dependencies | Partial | Explicit run requests and manifests allow conservative overlap inference. Accounting and other consumers lack universal reverse links. |
| 10 Revise | Partial | Factor vintages, package revisions and correction ancestry survive in specific domains. Avoid assuming latest represents prior state. |
| 11 Evaluate policy | Partial | Host settings, schedule override, fallback and local proposals have different authority. |
| 12 Preserve | Partial | Host holds and registered scans exist. Baseline writer and desktop paths differ. |
| 13 Preview | Partial | Host expiry preview is bounded, read-only and excludes byte pressure. |
| 14 Execute | Partial | Guarded scheduled execution exists. Baseline sink cleanup is independent. |
| 15 Verify | Partial | Payload hashes and receipt checks depend on the operation. Some restores remain unverified. |
| 16 Retrieve | Partial | Archive inspection and recovery exist. Universal normal-reader access after tier changes is unverified. |
| 17 Retain evidence | Partial | Disposition and transition logs record specific operations. No estate-wide disposition authority or audit completeness guarantee. |

## Implementation and acceptance boundary

The host assessment reports an eligible candidate, a hold, retained dependencies, unreadable
holds, incomplete scans or unidentified scope. A preview never authorizes execution. Existing
host settings drive the autonomous writer. A storage manager may request host age enforcement.
A deletion batch requires a readable receipt history, a durable intent and fresh eligibility.
Busy or changed files stay in place. A successful removal is recorded separately from a skip,
failure or cancellation. A subsequent pass starts with a fresh inventory. A missing outcome
calls for investigation. It grants no replay permission.

The writer must preserve the held GLD, sealed IWM and backtested SPY observations after restart
under each trigger. Only the unrelated QQQ fixture may be removed. Retained price times quantity
must equal 12656.250125 per partition. An older age receipt without a byte limit remains an age
decision. An unsupported or torn receipt must prevent the next deletion batch. See
`MarketDataDispositionTests`, `HostRetentionCoverageTests`, `JsonlAppendStreamTests` and the
browser retention safety tests. Existing `MarketDataTierLifecycleTests` exercise separate
verified-move and failed-transfer guarantees.

No holds expire automatically. No retention duration, entitlement, database schema, external
export or ledger state changes. The implementation does not authorize desktop-local cleanup,
generic orphan removal, historical reinterpretation or deletion of duplicate-looking observations.
The legacy maintenance constructor remains outside this host guarantee. The checks cannot detect
complete out-of-band removal of all copies of a register, and no scan can rule out new references
after its last read. For high-assurance maintenance, coordinate writers and validate backups.
Large histories increase repeated scan, digest and receipt rewrite costs. Measure these costs before
scaling up automatic cleanup. The bounded next step is desktop parity and an explicit root and
scope contract, followed by fixed-path archive safeguards and scoped reporting verification.

## Market data, local storage and operations

This section describes baseline `ae832f2b5d`. Storage paths below are relative to `src/Meridian.Storage/` unless qualified. Test names identify repository evidence, regardless of which suites ran for this change. The recovery unit below applies to durable data under the configured root. No separate disposal schedule or archive reader was verified for a population unless indicated.

| Population and significance | Owner, scope, creation and mutation | Discovery, dependencies and historical protection | Example evidence |
|---|---|---|---|
| Raw integration payloads, source evidence | Provider integrations retain run and payload IDs under `_integrations`, optionally tenant-scoped. `Integrations/FileProviderIntegrationManifestStore.Provenance.cs` rejects changes to retained payloads and checks manifest references | `GetRawPayloadAsync` supports quarantine replay with original and current manifest identities. Preserve both under source permissions. This path does not establish wire capture for every market feed | `FileProviderIntegrationManifestStoreTests.Provenance.cs` |
| Normalized ticks and historical OHLCV, replay inputs | `Meridian.Application/Pipeline/EventPipeline.cs` and `Backfill/BackfillCoordinator.cs` append through `Sinks/JsonlStorageSink.cs` and configurable `Policies/JsonlStoragePolicy.cs`. Optional WAL replay is at least once after durable flush | Retain provider, instrument, time, sequence and decimal values. `Meridian.Contracts/Domain/Models/HistoricalBar.cs` keeps legacy price basis unknown. Preserve raw and adjusted observations separately for marks and research. Age and byte sweeps diverge from scheduled controls at baseline | `HistoricalBarTests`, `JsonlAppendStreamTests`, `MarketDataDispositionTests` |
| Reconciled prices and comparisons, derived evidence | `Meridian.DataIntegration/Monitoring/DataQuality/CrossProviderComparisonService.cs` compares sources. `Meridian.Application/Accounting/CrossCheckedMarkPriceSource.cs` grades a primary price against independent raw closes | Retain source references, session, basis, tolerance and disagreement for valuation review. A secondary vote cannot replace the primary. A durable history of every live comparison was unverified | `CrossCheckedMarkPriceSourceTests` |
| Economic observation vintages, research evidence | `Backfill/FileFredEconomicDatasetStore.cs` creates scoped, immutable receipts with original pages and normalization policy under `research/fred-datasets` | Retrieve by tenant, company and SHA-256. Reads validate scope and schema v1/v2, with connector binding for v2. Keep historical receipts for as-of queries. No mutable latest alias or inferred redistribution right | `FredEconomicDatasetStoreTests` |
| Catalog, cold copies and columnar files, physical representations | `Services/StorageCatalogService.cs` rebuilds path snapshots. `Services/TierMigrationService.cs` records verified transfers. `Sinks/ParquetStorageSink.Compaction.cs` merges hourly parts atomically, recording merged names in daily footers for retry | Search via catalog or historical reader. Preserve partition identity and observation order. Unmerged parts can be durable yet invisible to daily readers. Archive integrity covers receipted transitions only. Provider restrictions follow content | `StorageCatalogServiceTests`, `TierMigrationServiceTests`, `ParquetStorageSinkTests` |
| Holds and lifecycle receipts, control evidence | `Lifecycle/MarketDataPreservationHold.cs` maintains a revisioned, hashed register. `MarketDataDependency.cs` names append-only disposition and tier logs under `_lifecycle` | Host diagnostics read release history, intent, outcomes and integrity. Active holds require explicit release. Preserve control history separately from market age. An intent without outcome needs investigation | `MarketDataDispositionTests`, `RetentionSafetyWorkflowTests` |
| Runtime logs, operational diagnostics | `Meridian.Core/Logging/LoggingSetup.cs` rolls text and optional JSON files at 16 MiB with a 30-file limit per sink | Restrict access to incident investigators. Rotation can lose older diagnostics. Financial journals and disposal receipts must survive independently | `LoggingSetupTests` |
| Configuration, operating basis | `Meridian.Application/Http/ConfigStore.cs` coordinates saves. `ConfigurationRevisionJournal.cs` binds the latest save and collector acknowledgment to configuration bytes in a companion file | Compare revision before diagnosing policy activation. A prepared write cannot prove activation. Keep secrets private and protect paths outside the recovery root separately. Full historical policy reconstruction unverified | `ConfigStoreTests`, `ConfigStoreCredentialPersistenceTests` |
| Security Master cache, rebuildable projection | `SecurityMaster/SecurityMasterProjectionCache.cs` atomically replaces in-memory snapshots and applies versioned updates from durable PostgreSQL changes | Queries can fall back to the durable store. Rewarm on reconnect. Cache eviction must preserve governed reads, historical terms and access boundaries. No archival need demonstrated for cache bytes | `SecurityMasterProjectionCacheTests` |

### Authority and access

- At baseline, `JsonlStorageSink.RetentionManager` applies age and size limits independently of scheduled disposition. `Policies/MarketDataRetentionScope.cs` excludes known record directories. A path filter and writer locks cannot establish financial eligibility.
- `Maintenance/ScheduledArchiveMaintenanceService.Disposition.cs` records intent and outcome and repeats eligibility before deletion. Its file fingerprint covers path, length and write time. The initial content digest does not detect a later equal-size, equal-timestamp rewrite. The legacy constructor can run without an assessor.
- `Meridian.Application/Composition/Features/MaintenanceFeatureRegistration.cs` registers sealed working sets independently of retained backtests in `Meridian.Ui.Shared/Services/WorkstationServiceCollectionExtensions.cs`. This contradicts the baseline assumption in `docs/architecture/storage-design.md` §2a that non-workstation hosts have zero sources. A successful scan of registered sources alone cannot prove all required sources were present. Compare commits `05c19c9aba`, `3ba8e057b0` and `8cffcbb7bd`.
- `Meridian.Ui.Shared/Endpoints/StorageLifecycleEndpoints.cs` exposes preview, holds, disposition receipts and archive integrity for diagnostics or storage managers. Host hold changes require storage management. Browser `data-operations-retention-safety.tsx` and `data-operations-archive-integrity.tsx` consume this evidence. WPF `Services/RetentionAssuranceService.ExecuteRetentionCleanupAsync` separately rechecks holds before local deletion but does not consult the host dependency assessor. `Meridian.Application/Commands/SymbolCommands.cs` lists archived symbols. `Meridian.Mcp/Tools/OperationsTools.cs` reads scoped operational evidence. No equivalent lifecycle enforcement via those CLI or MCP reads was established.
- `Export/AnalysisExportService.UsageRights.cs` assesses named uses. Omitted use yields no assessment. `ExportUsageRightsEvaluator` distinguishes assumed internal use from declared rights and blocks unestablished redistribution. Stored working sets do not certify retention rights.
- `docs/operators/failover-and-recovery.md` and `build/scripts/recovery/invoke-production-recovery.ps1` treat the dedicated PostgreSQL database and configured data root as a coordinated recovery unit. Preserve the authenticated manifest, encrypted dump and ZIP, and separately secured key. The documented fresh Linux drill checks a row and vault evidence. It cannot prove a retained archive restores original accounting totals. Database restore failure can leave a partial target. Retry in fresh isolation. Recent fixes include `360fdfabca` and `797718a5a7`.

### Five storage scenarios

| Challenge and owner | Baseline and consequence | Acceptance criterion and governance |
|---|---|---|
| Held tick file exceeds byte budget, storage host | Sink pressure can remove a partition protected in a host preview, breaking replay | Level 2 synthetic test must preserve bytes and checksum despite pressure. A hold grants no permission to move or export |
| Operator enters a shorter period with host policy absent, maintenance | Preview labels a what-if. The 365-day implicit fallback in scheduled maintenance has no regulatory standing | Level 2 preview must distinguish schedule, host, fallback and proposal. Unavailable host evidence remains unknown and preview changes nothing |
| Transfer interrupted before verification, tier migration | Atomic target publication and verification precede source removal. A failed copy may leave redundant data | Level 2 isolated test must retain source and exclude the failed attempt from successful archives. On restart inspect source, target and receipts before retry |
| Tier changes and compression, storage reader | `MarketDataStorageLocation` removes tier and compression from logical identity. `HistoricalDataQueryService.GetAvailableSymbols` examines top-level directories and flat names. A verified target alone cannot prove discovery | Level 2 compare the original symbol, event sequence, timestamps and decimal values through a supported reader. Explicitly report inaccessible partitions |
| Restricted source contributes to export, provider entitlement owner | Unnamed use can skip assessment. Unknown rights could travel with copied data | Level 2 require purpose and matching declared rights for redistribution. Reject unknown contributors before writing any export. Use synthetic providers only |

### Storage opportunities

Effort estimates cover development and continuing maintenance respectively. These proposals require scoped access and synthetic proof. None grants disposal authority.

| ID and beneficiary | Baseline problem and owner | Smallest change and dependencies | Accept or reject | Effort |
|---|---|---|---|---|
| S1. Capture operator | Sink age or byte pressure bypasses host protection | Storage owner must guard sink candidates with applicable holds and dependencies, or preserve them where authority is missing | Keep protected data and sidecars. Reject silent fallback to age-only deletion | Medium / medium |
| S2. Research custodian | Assessor can mistake a partial source set for complete | Composition owner declares required coverage for working sets and backtests, reports missing scans | Removing either required registration blocks disposal even if the remaining source is healthy | Small / low |
| S3. Audit reviewer | Revalidation and deletion are separate in scheduled maintenance | Storage owner coordinates writer leases, fresh digests, hold and dependency revisions with intent and outcome | Reject changed or locked content. Do not claim atomicity without participating reference writers | High / medium |
| S4. Desktop operator | WPF local cleanup lacks host dependency proof | Desktop owner replaces direct deletion with host assessment bound to matching root, subset and revision | Refuse offline or scope-mismatched execution. Never widen a preview into a full sweep | Medium / medium |
| S5. Recovery operator | `FileMaintenanceService.FindOrphansAsync` uses `DELETED_` and `_temp` prefixes. Scheduled cleanup can delete aged matches | Maintenance owner previews candidate reason, owner, lease and dependencies | Keep uncertain matches and quarantine. Reject age as sole evidence of abandonment | Medium / medium |
| S6. Capacity planner | Tier counts cannot distinguish compressed copies from distinct logical populations | Storage owner joins tier statistics and receipts by partition and verified payload hash, reporting compressed file lengths separately | One partition in two tiers shows both files. Reject claims of reclaimable bytes from hash equality | Medium / low |
| S7. Export reviewer | Optional purpose leaves a licensing gap | Export owner requires purpose on outbound flows and retains assessment basis and source declaration revision | Unknown external rights prevent publication. Keep provider records out of diagnostic output | Medium / medium |
| S8. Recovery owner | Fresh drills sample limited evidence | Extend recovery automation with a retained synthetic backup, manifest, hold generation and ledger checkpoint plus totals by book and currency | Verify historical totals, access boundaries and held references. Reject a matching file hash as sole financial proof | High / medium |

## Research, revision history and shared content

Paths below are relative to `src/`. Test class names identify existing coverage, separate from validation executed for this change. Where only ordinary reads are listed, no independent archival or loss recovery guarantee was established.

| Population and authority | Creation, identity and physical history | Use, protection and verification |
| --- | --- | --- |
| R1. Sealed market inputs, Storage | `Meridian.Storage/Lifecycle/FileResearchWorkingSetStore.cs` writes a v1 manifest under `_lifecycle/research-working-sets`. A seal ID identifies the selection. Dataset identity hashes layout, relative paths, sizes and digests. Sealing leaves the underlying partitions in place. | `ResearchWorkingSetEndpoints` lists and verifies. `Meridian.Backtesting/Engine/BacktestEngine.cs` checks scope and integrity before replay. Active seals protect partitions, including earlier partitions carried into the window. Retirement retains the manifest and ends that protection and replay permission. Provider rights are unestablished. Weekday presence cannot certify sessions or ticks. See `ResearchWorkingSetTests` and `ResearchWorkingSetReplayTests`. |
| R2. Research output, Strategy Builder | `Meridian.Backtesting/StrategyBuilder/StrategyBuilderEvidenceService.cs` validates a saved revision, runs it and records assumptions and the definition. `StrategyBuilderEvidenceStore.cs` appends tenant and company scoped JSON under `strategies/builder-research`. Thesis, evidence and recheck caps govern admission. | Definition review survives edits. The store counts unreadable records and checks snapshot identity. Evidence age affects review. No independent market retention source for these records was found. `StrategyBuilderEvidenceReviewTests` covers economic changes, older records and source agreement. |
| R3. Strategy revisions, Strategies | `Meridian.Strategies/Artifacts/StrategyArtifact.cs` computes an `sa1-` ID over canonical inputs including route, source revision, parameter map and universe. `StrategyArtifactRegistry.cs` locks and atomically publishes immutable JSON in `strategies/artifacts`. | Run references can share a version. Lookup recomputes the ID after restart. Preserve restricted code and parameters behind run access controls. The ID alone grants no execution authority. See `StrategyArtifactAndLiveAuthorizationTests`. |
| R4. Retained backtests, Strategies | `Meridian.Strategies/Services/StrategyRunResearchRecorder.cs` bounds detail and can return no run ID if retention fails. `Storage/StrategyRunStore.cs` within that project replays lifecycle snapshots by run ID. The file history implementation uses `operations/case-history.jsonl` and a chain checkpoint. | Scoped summaries and comparisons depend on retained requests, assumptions and metrics. Full fills and cash flows can be omitted. A retained result protects market scope through `Meridian.Ui.Shared/Services/RetainedBacktestMarketDataDependencySource.cs` when registered. See `StrategyRunResearchRecorderTests` and `MarketDataDispositionTests`. |
| R5. Simulation journals, Strategies | `Meridian.Strategies/Storage/JsonlStrategyRunLedgerArchive.cs` writes v1 JSONL under `strategies/run-ledgers` by run hash and content digest, including final lot evidence when available. History selects the authoritative digest and count. | `GetRunByIdAsync` loads detail, verifies SHA-256, schema, identity and count, then replays entries through ledger validation. Summary access need not load the archive. Preserve both history and referenced files. Simulation journals confer no posting rights. See `StrategyRunLedgerArchiveTests`. |
| R6. Restated pool factors, Security Master | `Meridian.Storage/SecurityMaster/Migrations/078_security_factor_observations.sql` enforces append-only observations with UUID, security, effective date, source, optional evidence, recording time, actor and numeric(20,12) factor. | `SecurityFactorObservations.cs` supports transitions and latest-per-date at a known-at cutoff. Preserve restatements separately from term changes to reproduce historical cash flows. Restrict evidence references. See `SecurityFactorObservationKnownAtTests` and `SecurityFactorObservationPostgresTests`. |
| R7. Report bytes, Reporting | `Meridian.Storage/Reporting/Migrations/001_reporting_artifact_blobs.sql` and `004_reporting_artifact_catalog_audit.sql` separate immutable tenant and SHA-256 blob identity from tenant, package and artifact identity. | `Meridian.Ui.Shared/Services/ReportingArtifactVaultService.cs` checks reads and audits access. Preserve all logical references. Migration `013_reporting_statement_reconciliation_authority.sql` also references blobs. A package scan cannot prove disposability. See `ReportingArtifactStoreTests` and `ReportingArtifactVaultServiceTests`. |

Relevant prior work includes retained Builder evidence in `5af003c74d`, retention in `05c19c9aba`, sealed working sets in `3ba8e057b0` and corrected-term lineage in `76835039b3`.

### Research scenarios

| Level 2 challenge and owner | Baseline behavior | Financial consequence and acceptance condition |
| --- | --- | --- |
| Retire a seal used by a backtest, Storage and Strategies | R1 stops protecting the data. R4 uses request dates and requested symbols or universe. It does not enumerate the seal's earlier partitions. | Reproduction may lose inputs. Require an explicit dependency or unresolved state for any carried-in partitions before disposal. Preserve the retired seal as evidence. |
| Omit strategy history, maintenance host | `Meridian.Application/Composition/Features/MaintenanceFeatureRegistration.cs` adds working sets. `Meridian.Ui.Shared/Services/WorkstationServiceCollectionExtensions.cs` adds backtests. `MarketDataDispositionBasis.DependencyCoverageComplete` checks that at least one scan ran and all registered scans succeeded. | A successful subset can miss retained users of a shared root. Require each applicable authority to attest coverage or block disposal. The risk follows from service composition. No production data was inspected. |
| Lose the journal of a visible run, Strategies | R4 summaries can survive while R5 detail fails. | Missing journals make lot and cash analysis unreliable. Report the specific missing dependency to an authorized viewer, preserve summary evidence and never substitute a zero balance. |
| Two packages retain the same bytes, Reporting | R7 can deduplicate within one tenant. Both catalog entries remain immutable. | Distinct release evidence must survive. Verify two logical reads and one blob in that tenant. Do not infer sharing rights across tenants or delete either reference. |

### Research opportunities

The R numbers above identify population, owner, access restrictions and source evidence. Effort estimates cover initial development and ongoing maintenance, respectively.

| Opportunity and beneficiary | Smallest useful addition and prerequisites | Acceptance and rejection tests | Effort |
| --- | --- | --- | --- |
| R1. Historical layout protection for researchers | Compare the active seal’s naming and date layout with the host before matching dependency scope. | Block coverage after a layout change. Reject a reinterpreted symbol or narrower date period. | Small / low |
| R1/R4. Carried-in history for researchers | Resolve retained working-set IDs to historical partition bounds even after retirement. Limit diagnostics to authorized identifiers. | Preserve earlier partitions needed by retained runs. Reject replay authorization from a retired manifest. | Medium / medium |
| R2. Builder evidence protection for researchers | Project retained assumptions and instrument windows into the dependency assessor. Suppress thesis text and tenant details. | A deleted editable definition leaves its evidence protected. Unreadable folders cannot yield a clean scan. | High / medium |
| R3–R5. Evidence health for run reviewers | Verify strategy revision and archived journal against one scoped run. Expose only status and remediation. | Identify missing, changed and legacy unbound references independently. Reject any claim of full reproducibility from hashes. | Medium / low |
| R1/R2. Session coverage for analysts | Compare a single sealed symbol with a versioned exchange calendar. Keep weekday evidence separately. | Distinguish holidays from unexplained gaps. Reject completeness claims for unknown calendars and intraday holes. | Medium / medium |
| R6. Restatement impact for valuation reviewers | Resolve retained projection observation IDs and their known-at cutoff against factor transitions. | Show the original and current factors without rewriting prior results. Reject a guessed link from matching values. | Medium / medium |
| R7. Storage attribution for reporting operators | Compare authorized catalog bytes with unique tenant blob lengths and reconciliation references. | Keep two logical uses visible and count one stored payload. Reject estimates of physical disk savings or cleanup authority. | Medium / low |

## Financial books and evidence

Each row names the writing or interpreting authority, essential historical dependencies, and a retrieval or recovery path. PG means PostgreSQL. Paths beginning with a folder name are relative to `src/Meridian.Storage/`. Many adapters there compile through links in `src/Meridian.Storage.Accounting/Meridian.Storage.Accounting.csproj`. Test names identify source evidence, independent of which tests ran in this change.

Keep the records and supporting versions in these rows within their authorized scope. No automatic age-based disposal right, provider redistribution right, or general-purpose archive reader was established for any row. Recovery below means the indicated retained-state read, replay or restart behavior. Database disaster recovery remains unverified. A journal subset can be packaged and replayed with `src/Meridian.Storage.Accounting/Packaging/PortableLedgerSnapshot.cs` and its balance checksum, without restoring all book controls and dependencies.

| Population and owner | Creation, physical evidence and mutation | Discovery, historical requirement and verification |
|---|---|---|
| F1 Security Master identifiers and terms | PG `SecurityMaster/PostgresSecurityMasterStore.IdentifierHistory.cs`, migrations 062 and 068. Added, amended, expired and removed identifiers retain source, provider and validity. Term formats have separate upgrades. | Resolve security, identifier kind, value, validity and revision before valuation. Preserve provider terms and distinguish unknown kinds. Identifier history alone cannot establish historical cash flows. `SecurityIdentifierHistoryPostgresTests` |
| F2 Corporate actions, Security Master and ledger | PG `SecurityMaster/PostgresCorporateActionCanonicalStore.cs` locks each security chain and reconciles economic fingerprints and successors. Ledger separately owns postings. | Follow superseded action IDs into approved lot mutations. Retain predecessor identity, source and posting proof even after disposal. `CorporateActionSuccessorAncestryTests` |
| F3 Banking payment and transaction evidence | PG `Banking/IBankingStore.cs`, `PostgresBankingStore.cs`. Payment intent IDs bind economics. Review transitions and bank evidence use distinct writes. | Retrieve by payment or transaction population by entity. Protect currency, reviewer and bank confirmation for reconciliation. Intent alone cannot prove settlement. `PostgresBankingIntegrityTests` |
| F4 Portfolio position observations | `Services/JsonlPositionSnapshotStore.cs` appends under `portfolios/owned/.../{runId}/{accountId}/snapshots.jsonl` with partition locking. | Scoped history and greatest AsOf support restart. Legacy unowned data stays separate. Maintain location or prove a working reader after tier movement. `PositionSnapshotStoreTests` |
| F5 Posted tax lots, ledger | PG `Ledger/PostgresLedgerJournalStore.AtomicTaxLots.cs` couples mutations and posting. `.HistoricalTaxLots.cs` reads book, security and book position as of an effective date. | Require book authority and preserve acquisition, basis, relief and successor lineage to reproduce gains. `AtomicTaxLotJournalStoreTests` |
| F6 Cash balances, ledger and external reconciliation | `Ledger/ILedgerBalanceSnapshotSource.cs` reads PG checkpoints plus journal tail. `src/Meridian.FinancialOperations/Reconciliation/FileAccountCashReconciliationStore.cs` atomically updates separate host-local account continuity records. | As-of balances need authenticated checkpoint, book dimensions and later entries. Scope index detects lost reconciliation files. Preserve migrated original and account boundaries. `LedgerBalanceCheckpointPostgresTests`, `AccountCashReconciliationContinuityTests` |
| F7 Posted journals, ledger | PG `Ledger/PostgresLedgerJournalStore.Replay.cs`, `.Audit.cs`. Immutable double entry, reversal and rebook under `docs/ai/context/accounting-context.md`. | Replay by authorized book. Preserve approval, source evidence, financial dates and corrections through close and reporting. `LedgerReplayAfterControlsPostgresTests` |
| F8 Financing contracts, Direct Lending | PG `DirectLending/IDirectLendingStateStore.cs` retains versioned events, terms and servicing revisions alongside projections. | Load by loan ID and trace history, command and remittance. Preserve actual applied amounts and original terms for accrual recovery. Limit access to loan authority. `PostgresDirectLendingCommandServiceTests.LifecycleReplay.cs` |
| F9 Reconciliation casework, break queue | `src/Meridian.Strategies/Services/PostgresReconciliationBreakQueueStateStore.cs` commits versioned rows, append-only audit, receipts and close locks. File implementation also exists. | Reopen queue state, verify case lineage and command identity. Preserve review history and close scope after resolution. `ReconciliationBreakQueueStoreContractTests` |
| F10 Fiscal close, ledger | PG `Ledger/PostgresLedgerJournalStore.FiscalYearClose.cs` finalizes against expected plan hash, controller role and scoped book. | `IFiscalYearCloseReceiptStore` reads book, fiscal year and optional receipt ID. Keep original journals and retained plan evidence. `FiscalYearClosePlanPostgresTests` |
| F11 Governed report and review, Reporting | PG `Reporting/PostgresReportingRunStore.cs`, `PostgresReportingArtifactCatalog.cs`. Package records bind run, series, revision, access, snapshot and manifest. | `src/Meridian.Ui.Shared/Services/ReportingRunReviewService.cs` compares comparable prior approved or released runs and verifies review identity. Preserve scope, approved output and historical basis separately. `ReportingRunReviewTests`, `ReportingArtifactVaultServiceTests` |
| F12 Brokerage dispatch evidence, execution | `src/Meridian.Execution/OrderManagement/BrokerageOrderRecoveryJournal.cs` uses optional file recovery store with checkpoints and tombstones. | Gateway-bound restore preserves dispatch identity and recovery uncertainty across restart. Guard against duplicate orders. Broker confirmation remains separate. `FileBrokerageOrderRecoveryStoreTests` |

### Financial scenarios

These are static challenges and proposed acceptance tests. All require Level 2 evidence review. Any real execution or destructive change requires separate authority.

| Challenge and owner | Current behavior and consequence | Preservation test |
|---|---|---|
| Prior valuation superseded after report release, F11 and F7 | Run comparison checks comparability and retained review identity. A replacement valuation could change reported NAV. | Retrieve both scoped revisions and original valuation support or name the missing dependency. Never recalculate the original using current marks. |
| Late corporate action after a disposal, F2 and F5 | Canonical ancestry and atomic successors determine basis. Losing the original can duplicate relief. | Retain both action IDs and original lot history. Refuse ambiguous predecessor or replay without an exact receipt. |
| Snapshot under an aging storage root, F4 | `Services/LifecyclePolicyEngine.cs` considers JSONL recursively, while the store reads fixed paths. A move risks an apparently empty account history. | With synthetic owned and legacy partitions, require the same authorized history after movement or refuse the move. Verify cross-scope reads stay empty. |
| Loan terms corrected after accrual, F8 | Event and terms versions coexist with projections. Current terms can produce different interest. | Restart from retained revisions, compare applied amounts and accrual dates, reject gaps or contradictory duplicate events. |

### Financial opportunities

Each ID refers to the owner, evidence, access restrictions and dependency in the population table. Effort estimates cover initial delivery and ongoing maintenance respectively.

| Opportunity and beneficiary | Smallest useful change and financial risk | Acceptance and rejection | Effort |
|---|---|---|---|
| F4 position partition protection for operators | Classify owned and legacy paths before migration so readers cannot lose portfolio history. | Refuse incompatible direct and recursive moves. Reject filename-only heuristics that sweep unrelated data. | Medium / low |
| F11 package health for report reviewers | Check each authorized package member against stored content, size and identity. A valid catalog can outlive readable bytes. | Name inaccessible members within scope. Reject exporting content or implying that every input is reproducible. | Medium / medium |
| F10 and F7 close evidence check for controllers | Given a receipt, resolve the exact book, plan, journals and checkpoint after restore. | Detect absent history. Reject substituting a later close or granting posting authority. | Medium / medium |
| F1 and F2 identifier history for valuation reviewers | Explain which identifier and action were valid and known on a pricing date. | Show amendments and unverified provider coverage. Reject a latest-symbol fallback or unrestricted redistribution. | Medium / medium |
| F5 successor trace for tax reviewers | Trace one disposed lot back through posting and action IDs to acquisition facts. | Reconcile basis and flag ancestry gaps. Reject inference from equal values or another book. | Medium / medium |
| F8 repair readiness for loan operations | Check version continuity, applied amounts and retained terms by loan before rebuilding accruals. | Identify exact missing versions. Reject replay under current terms or implicit repair. | Medium / medium |
| F6 and F9 reconciliation continuity for accountants | Compare one authorized account's retained continuity scope, break receipts and close locks after restore. | Separate missing from empty and preserve original statements. Reject automatic case closure and cross-account joins. | Medium / medium |

## Follow-up: guarded orphan cleanup (2026-12-20)

Reviewed at `c5390856` on `origin/main`. This follow-up implements S5 for the guarded host and
closes a gap in partition identity that S5 exposed. It is a Level 2 change because it alters which
files scheduled maintenance may delete.

| Finding at the baseline | Evidence | Change |
|---|---|---|
| Orphan cleanup deleted any data file whose path had a `DELETED_` or `_temp` segment once it was older than `OrphanAgeDays`. That included `ledger/`, `strategies/` and `reporting/` records. It skipped holds, dependents, coverage, receipts and the writer lock. The `WeeklyFullMaintenance` preset enables it. | `ScheduledArchiveMaintenanceService.RunCleanupAsync`, `FileMaintenanceService.DetermineOrphanReason`, `ArchiveMaintenanceSchedule.WeeklyFullMaintenance` | When an assessor is composed, `MarketDataRetentionSweep.RunOrphansAsync` assesses each candidate. Only eligible market-data partitions are deleted, through the same intent receipt, revalidation, hash binding and outcome receipt as retention. Receipts carry the `OrphanCleanup` authority. |
| A `DELETED_` rename hid a partition from holds and dependents on its original symbol. `DELETED_SPY/...` parsed as symbol `DELETED_SPY`. This also affected retention and capacity sweeps. | `MarketDataPartitionScope.FromPath`, `MarketDataPreservationHold.Covers`, `MarketDataDependency.Covers` | `MarketDataDispositionAssessor.Assess` also checks the scope without the marker and requires both scopes to be identified. |
| Operators could not see why an orphan candidate would be kept or deleted. | `GET /api/storage/health/orphans` lists names and reasons only | Read-only `GET /api/storage/lifecycle/orphan-preview` returns the age test and the assessment for each candidate. |

Remaining work:

- Hosts built with the legacy constructor still delete orphans by age alone. #4396 restricts
  that path to `.tmp` scratch files.
- `DeleteTemporaryFiles` still removes `*.tmp` older than 24 hours anywhere under the target paths.
- Neither the browser nor the WPF workstation displays the orphan preview yet.

Synthetic regression coverage is in `OrphanCleanupDispositionTests` and
`StorageLifecycleEndpointsTests.OrphanPreview_ExplainsEachCandidate_AndDeletesNothing`.
