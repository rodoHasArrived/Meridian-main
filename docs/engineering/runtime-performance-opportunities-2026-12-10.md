# Runtime performance opportunity portfolio — 2026-12-10

**Status:** draft
**Owner:** core-team
**Reviewed:** 2026-12-10
**Baseline:** `c9cad46c210f6d324387c26e2ce2b04bb81ffbb9` (`origin/main` fetched for this review)
**Scope:** runtime, storage, financial computation, application startup, desktop/web responsiveness, and a supporting generation-workload resource fix; document ingestion excluded

## Evidence and decision boundary

This dated investigation records 25 opportunities found in the reviewed source and during required validation. It is a decision aid for this performance batch, not a second roadmap or a statement of production capacity. The [companion measurement and implementation report](runtime-audit-performance-review-2026-12-10.md) owns the environment, commands, datasets, raw measurements, selected implementation contract, financial regression evidence, and validation results.

Only **O01, audit-chain verification**, and **O25, generation-snapshot payload retention**, advanced to controlled baseline and implementation measurements in this batch. O01 is the primary application workload; O25 is a supporting developer-workload memory improvement discovered during required generation. Their effects are separate and must not be added together. The other opportunities describe **source-confirmed operations with unmeasured performance impact**, unless the entry explicitly states that even the suspected repetition needs a consumer trace. An operation that allocates or repeats work is not, by itself, a demonstrated user bottleneck. Expected effects for unmeasured entries are directional hypotheses, not measured gains. No PostgreSQL query plan, Windows interaction result, browser latency result, or production ingestion throughput improvement is asserted by this portfolio.

The distinction between a library mechanism and a reachable consumer changes the priority materially. `CatalogSyncSink` has tests but no production construction site in the reviewed source; its expensive publication pattern is therefore a latent opportunity. Audit verification is exposed by the registered `StorageChecksumService` wrapper. The baseline WPF archive-health consumer separately constructs an unconfigured checksum wrapper, which does not reach that verifier. Repairing that consumer is a correctness/wiring change and must be reviewed separately from the optimization; it cannot be counted as a measured UI speedup.

### Existing mechanisms and work boundaries

Preserve and extend mechanisms already present:

- The historical acquisition service already limits active requests and has adaptive throttling. O04 concerns the number of waiting tasks, not the absence of concurrency control.
- Archive alignment reads already have conservative range filtering. O02 concerns general market-data queries and must retain compatibility for uncertain partitions.
- Catalog persistence already uses a durable snapshot publication seam and stale-writer fencing. O05 must not replace them with an in-memory cache or automatic rebase.
- Web routes already use lazy loading; polling has visibility/cancellation mechanisms; dense tables already support virtualization and keyboard/focus handling. XLSX code already loads lazily. O09–O13 address specific consumers and remaining work.
- WPF already has `BatchedObservableCollection`. O12 proposes using it in selected consumers, not introducing another collection framework.
- Maintained generation already captures full file contents for change detection and rollback, rejects unsupported symlinks, enforces file-mode and output-authority boundaries, and requires convergence. O25 preserves these controls, every fresh file read, the producer catalog, and the generation stamp contract.
- Portfolio views already use state/price-version caches and incremental repricing; ledger account reads already have per-account indexes; report security-reference capture already deduplicates symbols. None is treated here as an untouched full-population rebuild.
- Existing benchmarks include [ledger account reads](../../benchmarks/Meridian.Benchmarks/LedgerAccountReadBenchmarks.cs), [ledger report-pack provenance](../../benchmarks/Meridian.Benchmarks/LedgerReportPackProvenanceBenchmarks.cs), [retained evidence replay](../../benchmarks/Meridian.Benchmarks/RetainedEvidenceReplayBenchmarks.cs), [statement matching](../../benchmarks/Meridian.Benchmarks/StatementMatchingBenchmarks.cs), and [strategy-run reads](../../benchmarks/Meridian.Benchmarks/StrategyRunReadBenchmarks.cs). Extend these fixtures where applicable.

The reviewed work boundaries exclude overlap with [backtest metrics PR #4122](https://github.com/rodoHasArrived/Meridian-main/pull/4122), [acquisition limits PR #4130](https://github.com/rodoHasArrived/Meridian-main/pull/4130), [provider work PR #4125](https://github.com/rodoHasArrived/Meridian-main/pull/4125), and [provider simulation PR #4108](https://github.com/rodoHasArrived/Meridian-main/pull/4108). Security Master conflict/readiness work, bond scenario work, and tax-lot evidence work observed in other workstreams are also excluded from implementation. These are review-time coordination boundaries, not claims about their current merge status.

## Ranked priorities

The ranking balances reachable workflow, likely resource envelope, confidence in the operation pattern, financial risk, implementation cost, and the ability to obtain credible evidence. It is an **investigation priority ranking**, not a ranking of measured production improvements. O01 was selected as the primary application improvement; O25 was selected as a supporting developer-workload memory fix after a required generation run was killed. The remaining entries retain their measurement gate.

| Rank | Opportunity | User/resource significance | Evidence and confidence | Cost and financial risk | Decision |
| --- | --- | --- | --- | --- | --- |
| 1 | **O01 — finite audit-chain streaming** | Removes retention of an entire growing audit log during evidence verification; can also avoid reading a suffix after the first invalid record | Reachable storage wrapper; eager baseline read verified; controlled measurements owned by companion report | Small implementation; low arithmetic risk, meaningful snapshot/cancellation risk | Selected as one coherent workload improvement, with independent integrity and ownership regressions |
| 2 | **O25 — share byte-identical generation-snapshot payloads** | Required generation retained multiple copies of a large source population; a real generation attempt was killed | Controlled four-snapshot fixture shows substantially lower traced retained/peak memory with identical fresh-read volume; timing remains noisy | Small; rollback authority and complete change detection must remain intact | Selected supporting developer-workload resource fix; no application-speed or reliable elapsed-time gain claimed |
| 3 | **O03 — bounded, cancellable archive discovery** | Large archive trees can consume time/memory before a narrow replay or verification reads its first event | Complete-tree enumeration and materialization confirmed; runtime impact unmeasured | Small–medium; archive selection and ambiguity semantics must remain exact | Measure discovery alone before changing traversal |
| 4 | **O09 — virtualized portfolio holdings** | Large holdings populations can create avoidable browser DOM/render work on an ordinary workstation | Specific consumer omits an existing virtual mode; browser impact unmeasured | Small–medium; selection, accessibility, and completeness risks | Profile the consumer and reuse existing table behavior if justified |
| 5 | **O21 — one ledger-period population per report** | Repeated period scans grow with journal history even when a report covers a short interval | Repeated helper scans confirmed; existing financial benchmark available | Small–medium; exact ordering, period boundaries, and provenance required | Extend existing benchmark; require identical report artifacts |
| 6 | **O04 — fixed historical-acquisition workers** | Waiting-task population grows with requested instrument universe despite bounded active requests | Per-symbol task creation confirmed; retained-memory impact unmeasured | Medium; throttling, cancellation, ordering, and receipts need preservation | Measure large universes without provider traffic; coordinate with acquisition limits work |
| 7 | **O07 — batched PostgreSQL artifact commands** | A large report package executes one insert command per artifact while holding one transaction | Sequential command pattern confirmed; no representative database latency/plan evidence yet | Medium; exact retries, tenant scope, and atomicity are non-negotiable | Obtain isolated PostgreSQL evidence before choosing batching |

O14 is the next-tier preventive observability priority: its startup timing boundary includes runner lifetime, but readiness coordination and representative cold/warm measurements remain necessary. O20 may ultimately have greater user impact than several ranked entries, but it requires persistence/recovery work before any credible low-risk optimization. O17 is a self-contained financial-computation candidate, but formula semantics create a larger equivalence surface than O01. O05 is not ranked because it is unwired. O19 is deferred because of active overlapping work.

## Measurement and acceptance rules shared by all opportunities

Use deterministic synthetic data with explicit cardinality, distribution, price basis, account scope, evidence revisions, and missing-information cases. Record the exact commit, runtime/build settings, hardware/container limits, cache state, warm-up, repetitions, allocation method, and measurement variability. Report median and high-percentile latency only when the sample population supports them. A developer environment demonstrates a result for that environment; it does not establish production capacity.

Measure work removal as well as elapsed time: source bytes read, queries/commands issued, files opened, objects retained, parses performed, collection notifications, or DOM nodes. Test concurrency and cancellation at deterministic coordination points. Prefer structural budgets and output equivalence over wall-clock CI assertions. Include any additional memory, indexing, cache maintenance, serialization, and recovery cost in the comparison; do not add overlapping gains as though they were independent.

Financial acceptance includes identical decimal arithmetic and rounding, stable ordering, source identity and historical cutoffs, account/tenant authorization, missing values distinct from zero, and preserved retained evidence. Request-local reuse needs an immutable identity and a finite lifetime; mutable authoritative state must not leak through a cache. A failed or cancelled operation must preserve the original transaction/recovery contract. Reject or narrow a candidate when it has no meaningful measured benefit or introduces complexity disproportionate to that benefit.

## Storage, ingestion, and resource management

### O01 — Stream a finite opened audit-chain generation

**Workflow and evidence.** Archive integrity verification through [StorageChecksumService.VerifyAuditChainAsync](../../src/Meridian.Storage/Services/StorageChecksumService.cs) delegates to [AuditChainService.VerifyChainAsync](../../src/Meridian.Storage/Services/AuditChainService.cs). At the baseline, the verifier calls `File.ReadAllLinesAsync` before validating individual records. [AtomicFileWriter.AppendLinesAsync](../../src/Meridian.Storage/Archival/AtomicFileWriter.cs) publishes append successors through replacement. This is the selected measured workload; the companion report owns all numerical results.

- **Optimization / smaller alternative:** Read one line at a time from one opened handle, bounded to its initially captured byte length, while retaining the existing verification loop. Reuse the catalog's finite-read semantics instead of adding a second implementation. A smaller fallback is retaining only a reproducible benchmark and regression fixture if the implementation does not show a worthwhile resource benefit.
- **Expected effect:** Avoid retaining the entire log's line array and strings; avoid unused suffix processing after a first failure. A valid full pass still rehashes each referenced source file. No cache of file hashes is proposed, even when several records name the same file.
- **Risk / effort / maintenance:** Small code change and low ongoing cost. Snapshot ownership, Windows atomic replacement sharing, premature truncation, BOM/blank lines, first-failure metadata, and cancellation have meaningful correctness risk. No cryptographic or arithmetic change is permitted.
- **Measurement:** Compare identical valid, early-invalid, and late-invalid synthetic chains; record allocations, retained/peak memory where available, time variability, and exact result tuples. Include independently BCL-generated hashes, more than one source file, atomic successor publication, and captured-length tests.
- **Acceptance / rollback:** For stable, readable captured inputs, exact validity, checked count, path/time, ordering, cancellation behavior, and source bytes must remain equivalent. A late I/O failure remains invalid but may report the already checked prefix instead of the eager reader's zero count. A captured reader must not follow a newly published successor or accept premature EOF. Keep the change only for a demonstrated resource improvement with these invariants; revert on any integrity regression. The separately discovered WPF wrapper wiring defect must remain identified as a correctness correction, not part of an additive speedup claim.

### O02 — Prune demonstrably irrelevant archive partitions for narrow queries

**Workflow and evidence.** [JsonlMarketDataStore.QueryAsync / EnumerateCandidateFiles](../../src/Meridian.Storage/Store/JsonlMarketDataStore.cs) filters candidate paths by symbol, then reads/deserializes records before applying the complete query predicate. [ReplayEndpoints](../../src/Meridian.Ui.Shared/Endpoints/ReplayEndpoints.cs) supplies symbol/time/limit queries. [Alignment reads](../../src/Meridian.Storage/Store/JsonlMarketDataStore.Alignment.cs) already have `MayCoverAlignmentRange`; that mechanism is evidence of an existing conservative design, not proof it is safe for every archive layout. Performance impact is unmeasured.

- **Optimization / smaller alternative:** Exclude a file only when supported, trustworthy partition metadata proves its contents cannot overlap the requested range/type. Keep an unknown/legacy fallback and the exact per-event predicate. The smaller first step is counting candidate files, opened files, and decoded bytes.
- **Expected effect:** Less I/O, decompression, and deserialization for a short historical window in a long archive. Broad queries may see little benefit.
- **Risk / effort / maintenance:** Medium effort and medium–high maintenance because legacy naming, late/out-of-partition records, gzip/plain ambiguity, and corruption accounting can defeat filename assumptions. Do not silently change which malformed evidence is reported.
- **Measurement:** Query a small interval within multiple years of synthetic partitions, including uncertain names, compressed files, late events, and mixed event types. Compare exact returned identity, values, ordering, and diagnostic behavior.
- **Acceptance / rollback:** Pruned files must be provably irrelevant under the supported contract. Roll back any omitted observation or changed integrity policy; do not retain filename heuristics merely because a normal fixture is faster.

### O03 — Make archive discovery cancellable and avoid excluded subtree traversal

**Workflow and evidence.** [JsonlArchiveFiles.Enumerate](../../src/Meridian.Storage/Replay/JsonlArchiveFiles.cs) enumerates the whole directory tree, filters internal paths afterwards, deduplicates/groups logical representations, sorts, and materializes the result. Discovery has no cancellation parameter. The complete-tree work is source-confirmed; its share of end-to-end latency is unmeasured.

- **Optimization / smaller alternative:** Use cancellable traversal that avoids descending into directories already excluded by the existing archive contract, while retaining deterministic logical-path grouping and ambiguity rejection. The smaller change is adding cancellation checkpoints during current discovery.
- **Expected effect:** Earlier cancellation and fewer visited entries when staging/recovery/internal subtrees dominate. Deterministic ordering may still require a bounded final population of candidate metadata.
- **Risk / effort / maintenance:** Small–medium effort, low maintenance. Preserve filesystem case semantics, supported directory rules, duplicate representation detection, and errors; do not invent a new symlink policy within a performance change.
- **Measurement:** Build synthetic trees with many excluded files and a small valid archive; count visited/candidate files and allocated bytes. Trigger cancellation from a deterministic enumeration checkpoint rather than a sleep.
- **Acceptance / rollback:** Ordered candidates and refusal cases must match the baseline for uncancelled input, with no staging/recovery leakage. Revert any selection difference or ineffective traversal complexity.

### O04 — Bound waiting historical-acquisition work as well as active requests

**Workflow and evidence.** [HistoricalBackfillService](../../src/Meridian.Application/Backfill/HistoricalBackfillService.cs) already uses a semaphore, adaptive limits, and a serialized batch-commit seam, but creates a task for every sorted symbol and awaits `Task.WhenAll`. A large instrument population therefore creates a large waiter/task population even when few requests run. The resource effect is unmeasured.

- **Optimization / smaller alternative:** A fixed worker set consumes the priority-ordered sequence, preserving existing provider admission, throttling, receipt, and flush rules. The smaller step is measuring waiter/task retention without changing scheduling. Coordinate with acquisition resource-limit work before editing this service.
- **Expected effect:** Scheduling state should scale primarily with worker count rather than the full symbol universe; provider-limited elapsed time may be unchanged.
- **Risk / effort / maintenance:** Medium effort and maintenance. Preserve request priority/fairness, provider-specific price basis, completeness, identities, cancellation, partial failures, and serialized admission evidence.
- **Measurement:** Use deterministic simulated providers with 1,000/10,000/100,000 symbols, delayed responses, throttling, and cancellation. Record active/waiting work, allocation/peak memory, completed symbols, receipts, and cancellation checkpoints.
- **Acceptance / rollback:** Same bars, completeness decisions, and failure evidence; no dispatch after cancellation; active request bounds remain enforced. Revert if fairness, evidence persistence, or cancellation changes, or if provider work dominates and resource savings are negligible.

### O05 — Batch catalog publications only after establishing an actual consumer

**Workflow and evidence.** [CatalogSyncSink.SyncDirtyPathsAsync](../../src/Meridian.Storage/Sinks/CatalogSyncSink.cs) calls `UpdateFileEntryAsync` for each dirty path and later `SaveCatalogAsync`. The concrete [StorageCatalogService](../../src/Meridian.Storage/Services/StorageCatalogService.cs) routes mutations through [MutateCatalogAsync and durable snapshot publication](../../src/Meridian.Storage/Services/StorageCatalogService.Persistence.cs), including complete candidate copies, summaries, validation, retained-generation checks, and publication. **No production construction of this sink was found at the reviewed baseline.** Its repeated publication pattern is confirmed; host ingestion impact is not established.

- **Optimization / smaller alternative:** If a reachable workload justifies activation, add an optional atomic batch capability to the concrete catalog service and an explicit consumer path. Preserve compatibility for arbitrary `IStorageCatalogService` implementations. A smaller alternative is a latent-library benchmark or removal of a redundant final save only after its durability contract is established.
- **Expected effect:** One durable candidate generation for prepared successful paths can replace repeated whole-catalog publications. This is not a current production throughput claim.
- **Risk / effort / maintenance:** Medium effort, low–medium maintenance. Preserve cumulative dirty baselines, input ownership, missing/compressed path handling, plain-to-gzip retirement, crash recovery, and the stale-writer digest fence. Never reload/rebase stale cumulative counters automatically; doing so can overwrite newer same-file evidence.
- **Measurement:** Vary catalog size and dirty-path count; count generations, serialized bytes, allocations, and gate duration. Inject preparation, publication, cancellation, and external-writer faults.
- **Acceptance / rollback:** Prepared successful paths publish atomically; failed paths stay dirty; whole-publication failure retains the retry set; restart evidence is identical. Revert on any lost tracker, weakened fence, or absent useful consumer/benefit. Do not combine its hypothetical savings additively with O06.

### O06 — Reduce catalog defensive-copy cost without exposing mutable authority

**Workflow and evidence.** [StorageCatalogService.Persistence.CloneCatalogValue](../../src/Meridian.Storage/Services/StorageCatalogService.Persistence.cs) uses JSON serialization/deserialization for defensive copies. [Catalog query methods](../../src/Meridian.Storage/Services/StorageCatalogService.cs), including `GetFilesForSymbol`, `GetFilesForDateRange`, `GetFilesForEventType`, and `SearchFiles`, return copied data. Copy cost and query frequency are unmeasured.

- **Optimization / smaller alternative:** Implement exact typed deep copies for frequently returned `IndexedFileEntry` values and direct logical-path retrieval against a captured read generation when consumer evidence warrants it. The smaller change is copying only that entry type; leave persisted canonicalization and snapshot validation unchanged.
- **Expected effect:** Less temporary serialization and fewer allocations for metadata queries; the retained catalog and publication cost remain.
- **Risk / effort / maintenance:** Medium effort and maintenance. A handwritten copier must track every nested field, null/default distinction, and future schema addition. Returning shared mutable lists or objects is unacceptable.
- **Measurement:** Retrieve 1/100/10,000 rich entries; compare allocations and exact serialized properties. Mutate every returned nested collection and verify the authority/sibling snapshots remain unchanged.
- **Acceptance / rollback:** Equivalent values and ownership isolation with a meaningful measured reduction. Revert on omitted fields, mutable aliasing, or maintenance cost exceeding the benefit. Do not report savings separately from O05 when both remove the same copies.

### O07 — Batch PostgreSQL artifact inserts while retaining one atomic package transaction

**Workflow and evidence.** [PostgresReportingArtifactCatalog.AddPackageAsync](../../src/Meridian.Storage/Reporting/PostgresReportingArtifactCatalog.cs) inserts a package and awaits `InsertArtifactAsync` separately for each artifact within the same transaction. The command pattern is confirmed; there is no representative database latency or query-plan evidence in this review.

- **Optimization / smaller alternative:** Evaluate bounded `NpgsqlBatch` execution using the current SQL and transaction. The smaller alternative is transport batching only, before considering COPY, schema changes, or indexes.
- **Expected effect:** Fewer sequential command round trips for large packages. Server write volume, index maintenance, and transaction guarantees still apply.
- **Risk / effort / maintenance:** Medium effort, low maintenance if SQL semantics remain unchanged. Preserve tenant scope, exact duplicate retries, payload hashes, command failure attribution, cancellation, and all-or-nothing visibility.
- **Measurement:** Use an isolated disposable PostgreSQL fixture with 1/100/1,000/10,000 artifacts, record command/round-trip counts, transaction time, allocation, and write cost. Obtain actual plans before proposing any index; include rollback and conflicting retry cases.
- **Acceptance / rollback:** Identical retained package/artifact evidence, no partial commit, and demonstrably useful latency or resource savings. Revert on changed error/idempotency behavior or a batch memory penalty that outweighs saved round trips.

### O08 — Establish a truthful deduplication retention envelope

**Workflow and evidence.** [PersistentDedupLedger](../../src/Meridian.Application/Pipeline/PersistentDedupLedger.cs) retains a time-based identity cache; its `maxInMemoryEntries` threshold triggers expired-entry cleanup rather than evicting still-valid identities. The prefix cache also grows with distinct identity-prefix combinations. Sustained high-cardinality memory behavior is unmeasured. An entry threshold must not be described as a hard cap on valid retained identities.

- **Optimization / smaller alternative:** First add a reproducible capacity fixture and bounded aggregate diagnostics for live/reserved/expired entries, prefix count, and compaction. A storage-backed identity lookup design is a separate measured decision. The smaller alternative is documenting the actual envelope with a benchmark.
- **Expected effect:** Preventive visibility into the practical self-hosted limit; no speedup is assumed. It can determine whether a later resource-management change is warranted.
- **Risk / effort / maintenance:** Small–medium diagnostic effort, low maintenance. Arbitrary eviction, TTL shortening, or dropping provenance would weaken duplicate guarantees. Metrics must have bounded labels and contain no account/instrument payloads.
- **Measurement:** Seed increasing unique populations, interleave duplicates/reservations, advance controlled time, compact, and restart. Record retained bytes, operation cost, and bounded metric cardinality.
- **Acceptance / rollback:** Every valid retained identity still rejects duplicates before and after restart. Instrumentation overhead must be small and explicit. Remove diagnostics that materially burden the hot path; reject any memory optimization that forgets valid identities.

## Application startup and user interfaces

### O09 — Use existing virtualization for large portfolio holdings

**Workflow and evidence.** The holdings [portfolio screen](../../src/Meridian.Ui/dashboard/src/screens/portfolio-screen.tsx) instantiates [TableWorkbench](../../src/Meridian.Ui/dashboard/src/components/meridian/table-workbench.tsx) without its virtual-mode opt-in. The shared table already supports virtualization. The DOM/render impact for representative portfolios is unmeasured.

- **Optimization / smaller alternative:** Adopt the existing virtual table contract for this consumer. A smaller alternative is a clearly disclosed bounded page, with complete financial totals and an explicit route to the remaining rows.
- **Expected effect:** Bound mounted row/DOM work as holdings grow; do not infer faster valuation or network responses from fewer rendered rows.
- **Risk / effort / maintenance:** Small–medium effort, low–medium maintenance. Preserve keyboard navigation, focus, selection, accessibility, row identity, totals, and distinct missing/partial states.
- **Measurement:** Use browser profiling with 1,000/10,000 holdings; record DOM count, render commits, heap, and input/scroll latency across repeated interactions.
- **Acceptance / rollback:** Exact financial values and visible completeness, stable selected/focused rows, and measured interaction/resource improvement. Revert on accessibility or selection regressions; successful compilation is not UI performance evidence.

### O10 — Reuse immutable portfolio projections across unrelated renders

**Workflow and evidence.** [usePortfolioScreenViewModel](../../src/Meridian.Ui/dashboard/src/screens/portfolio-screen.view-model.ts) calls `buildPortfolioScreenViewModel` during each render. The [portfolio screen](../../src/Meridian.Ui/dashboard/src/screens/portfolio-screen.tsx) memoizes work using a newly built `positionRows` value. Repeated construction is visible in source; its contribution to commit time is unmeasured.

- **Optimization / smaller alternative:** Separate source-derived immutable holdings/chart projections from selection and transient interaction state. The smaller change is memoizing one measured expensive mapping.
- **Expected effect:** Fewer allocations and repeated formatting/projection work when financial inputs have not changed.
- **Risk / effort / maintenance:** Medium effort and maintenance. Dependencies must include account/fund scope, evidence/data revisions, valuation/configuration inputs, and missing/error states. Memoization must not preserve stale financial rows.
- **Measurement:** Profile repeated selection, sort, and panel interactions with fixed source data, then change each relevant revision. Compare exact row, chart, total, and warning outputs.
- **Acceptance / rollback:** Unrelated interactions avoid measured recomputation; every financial/scope revision invalidates correctly. Revert on stale output, ambiguous mutable dependencies, or negligible savings.

### O11 — Decouple saved-view request identity from local table URL state

**Workflow and evidence.** [TableWorkbench](../../src/Meridian.Ui/dashboard/src/components/meridian/table-workbench.tsx) keys its saved-view fetching effect by `workbenchId` and `sourceKey`; the [portfolio consumer](../../src/Meridian.Ui/dashboard/src/screens/portfolio-screen.tsx) supplies `location.search` as the source key. Local URL changes may therefore repeat saved-view requests and reset state. The actual network/request sequence remains to be traced.

- **Optimization / smaller alternative:** Define a key containing the true authorized data scope rather than every local sort/search parameter. The smaller change is correcting this one consumer after recording its request pattern.
- **Expected effect:** Fewer repeated GETs and avoidable state resets during local table interaction; no backend query-time improvement is assumed.
- **Risk / effort / maintenance:** Small effort and low maintenance, but account/fund/source scope must remain part of identity. Preserve stale-response rejection and cancellation when switching scope.
- **Measurement:** Count network requests while sorting/searching and while changing account/fund/permissions. Interleave deliberately reordered responses.
- **Acceptance / rollback:** Pure local changes do not cause unnecessary fetches, while every authorization/data-scope change refetches or invalidates appropriately. Revert if state or saved views cross scopes.

### O12 — Batch selected WPF collection replacements

**Workflow and evidence.** [StrategyRunLedgerViewModel](../../src/Meridian.Wpf/ViewModels/StrategyRunLedgerViewModel.cs), [StrategyRunPortfolioViewModel](../../src/Meridian.Wpf/ViewModels/StrategyRunPortfolioViewModel.cs), and [AccountingCloseViewModel](../../src/Meridian.Wpf/ViewModels/Accounting/AccountingCloseViewModel.cs) clear and add result items individually. [BatchedObservableCollection](../../src/Meridian.Wpf/Workstation/ViewModels/Base/BatchedObservableCollection.cs) already provides batched replacement. Actual Windows notification/render cost is unmeasured.

- **Optimization / smaller alternative:** Use existing batched replacement for a measured consumer, preserving dispatcher ownership. The smaller change is one large ledger view rather than a framework-wide conversion.
- **Expected effect:** Fewer collection notifications and repeated layout passes when publishing a large complete result.
- **Risk / effort / maintenance:** Medium effort, low–medium maintenance. Reset notifications can change selection, expanded rows, current item, and focus; lifecycle/cancellation must prevent stale publication.
- **Measurement:** On Windows, compare 1,000/10,000 records, notification counts, dispatcher latency, selection behavior, and interaction during replacement.
- **Acceptance / rollback:** Exact rows/order/financial totals with stable selection semantics and measured responsiveness. Revert if reset behavior damages interaction. Linux compilation and stub tests cannot establish this result.

### O13 — Avoid repeated table-export cell matrices where the format permits

**Workflow and evidence.** `exportShown` in [TableWorkbench](../../src/Meridian.Ui/dashboard/src/components/meridian/table-workbench.tsx) uses [table-export](../../src/Meridian.Ui/dashboard/src/lib/table-export.ts): `buildShownExport` creates a cell matrix and CSV/XLSX helpers produce further representations. XLSX is already lazily imported. Export peak memory and main-thread interference are unmeasured.

- **Optimization / smaller alternative:** Generate bounded CSV chunks directly from the exact shown/export contract, with cancellation and progress where useful. Assess XLSX separately because the library may need a complete matrix. A smaller alternative is an explicit export limit with a clear completeness explanation.
- **Expected effect:** Lower duplicate cell/string retention for large CSV exports. File bytes still need to be generated; some browser APIs may retain the final blob.
- **Risk / effort / maintenance:** Medium effort and maintenance. Preserve decimal text, formatting, missing values, formula escaping, footer totals, column order, and source context.
- **Measurement:** Compare deterministic exported bytes and parsed cells, peak heap, main-thread stalls, and cancellation for large shown populations.
- **Acceptance / rollback:** Exact exported financial content and a measured memory/interaction benefit. Revert on altered escaping, precision, footer semantics, or a streaming abstraction that merely relocates buffering.

### O14 — Separate startup readiness duration from application lifetime

**Workflow and evidence.** [StartupOrchestrator](../../src/Meridian.Application/Composition/Startup/StartupOrchestrator.cs) awaits `ExecutePlanAsync` before `CompleteStartup`. [WorkstationModeRunner](../../src/Meridian.Application/Composition/Startup/ModeRunners/WorkstationModeRunner.cs) and [CollectorModeRunner](../../src/Meridian.Application/Composition/Startup/ModeRunners/CollectorModeRunner.cs) include a long-lived wait. Consequently the outer timing boundary can include application uptime. This boundary defect is source-confirmed; startup duration and user impact are unmeasured. Workstation startup already logs a narrower `StartAsync` timing.

- **Optimization / smaller alternative:** Record explicit readiness completion separately from runner lifetime and add repeatable cold/warm startup measurement. The smaller change is correcting the metric boundary alone, coordinated with readiness work.
- **Expected effect:** Trustworthy diagnostics and a basis for later initialization work; this is not itself a startup speedup.
- **Risk / effort / maintenance:** Medium integration effort, low maintenance. Essential authorization, tenant/configuration checks, and required schema/data readiness must complete before the readiness milestone.
- **Measurement:** Use deterministic runner coordination to prove that additional uptime does not inflate startup duration; then record actual cold/warm time to useful interaction with environment/cache details.
- **Acceptance / rollback:** Successful readiness, failed startup, and cancelled startup produce distinct truthful states. Revert any milestone that reports ready before mandatory checks, or duplicates/conflicts with the existing readiness contract.

### O15 — Trace and reduce repeated startup configuration preparation

**Workflow and evidence.** [SharedStartupBootstrapper](../../src/Meridian.Application/Composition/Startup/SharedStartupBootstrapper.cs), [ConfigurationService](../../src/Meridian.Application/Services/ConfigurationService.cs), [TenantPostureHostedService](../../src/Meridian.Application/Composition/TenantPostureHostedService.cs), and [StorageFeatureRegistration](../../src/Meridian.Application/Composition/Features/StorageFeatureRegistration.cs) include configuration reads/preparation at different composition stages. A call trace is required before claiming these all execute redundantly in the same mode.

- **Optimization / smaller alternative:** Reuse an explicitly versioned immutable startup configuration snapshot only where semantics match. The smaller change is removing one demonstrated repeat read/parse.
- **Expected effect:** Less startup I/O/allocation and fewer expensive graph preparations if traces confirm duplication.
- **Risk / effort / maintenance:** Medium effort and maintenance. Strict fail-closed guard parsing differs from tolerant configuration loading. Reload behavior, resource ownership, authorization, and configuration revisions must remain explicit; a generic parser swap is unsafe.
- **Measurement:** Count reads/parses per startup mode and dependency graph, then compare cold/warm allocation and readiness duration with valid, invalid, changed, and missing configuration.
- **Acceptance / rollback:** Same validation/refusal and reload decisions with fewer demonstrated redundant operations. Revert stale snapshots, changed guard semantics, or complexity without meaningful measured benefit.

### O16 — Propagate cancellation through WPF startup helpers

**Workflow and evidence.** [App.SafeOnStartupAsync](../../src/Meridian.Wpf/App.xaml.cs) receives a token but calls first-run, configuration, offline-tracking, and background-service helpers without passing it, although their signatures accept cancellation. The propagation gap is confirmed; actual shutdown/cancellation delay is unmeasured.

- **Optimization / smaller alternative:** Forward the lifecycle token and establish consistent ownership/disposal for partial initialization. The smaller change is one helper with a deterministic close-during-start test.
- **Expected effect:** Avoid unnecessary initialization and post-close work when the user cancels or closes during startup.
- **Risk / effort / maintenance:** Small–medium effort, low maintenance. Partial service construction must be cleaned up without skipping required readiness checks or publishing callbacks after shutdown.
- **Measurement:** Use coordinated initialization stages and a real Windows lifecycle test; record completion/cancellation checkpoints and remaining background work without timing sleeps.
- **Acceptance / rollback:** Cancellation interrupts safely, resources are disposed once, and no post-close UI publication occurs. Revert if partial initialization leaves services live or changes startup failure handling. No Windows runtime result is claimed here.

## Financial computation, reporting, and retained evidence

### O17 — Prepare report formulas once per immutable render plan

**Workflow and evidence.** [ReportWriterGridEngine.ApplyFormulas](../../src/Meridian.Reporting/ReportWriterGridEngine.cs) prepares an expression evaluator and resolver closures for each row/formula combination. Repeated preparation is source-confirmed; its share of report time is unmeasured. Existing small-sample type inference is not treated as a consequential target.

- **Optimization / smaller alternative:** Build an immutable per-render expression plan while retaining row-specific resolution. The smaller alternative is reusing only measured resolver preparation before changing parsing.
- **Expected effect:** Fewer parses and short-lived objects in wide/long formula grids; decimal evaluation work still occurs for each applicable cell.
- **Risk / effort / maintenance:** Medium effort/maintenance and medium–high financial semantic risk: conditional skipped branches, hyphenated references, duplicate names, overflow, rounding, warning order, and lineage must remain exact.
- **Measurement:** Extend deterministic grids across 1,000/10,000/100,000 rows and 1/5/10 formulas. Compare full serialized grid outputs, warnings, provenance, parse counts, allocation, and duration.
- **Acceptance / rollback:** Exact independent expected decimals and identical error/lineage behavior with meaningful measured savings. Revert if formula execution order or failure semantics change.

### O18 — Capture request-local NAV reference inputs with correct historical semantics

**Workflow and evidence.** [NavAttributionService.AttributeAsync / ComputeNavAsync](../../src/Meridian.Reporting/NavAttributionService.cs) performs ticker lookups while computing consolidated/entity/sleeve/vehicle views across accounts. Repeated lookup opportunities are visible, but actual query counts are unmeasured. The `asOf` input is not used by the observed Security Master lookup, which is a separate historical-correctness concern requiring resolution before reuse is safe.

- **Optimization / smaller alternative:** Capture immutable, correctly scoped/versioned references once within the request. The smaller change is deduplicating one proven repeated lookup after establishing the time contract. Do not install a persistent current-ticker cache for historical NAV.
- **Expected effect:** Fewer lookups for repeated instruments across compatible views, without sharing mutable valuation state.
- **Risk / effort / maintenance:** Medium effort/maintenance, high financial risk until historical semantics are settled. Preserve tenant/account scope, security identity, reference versions, currency/units, unknown values, and applicable cutoffs.
- **Measurement:** Record lookups and latency across many accounts with overlapping instruments, corrected reference data, and differing historical cutoffs; compare independently established NAV/attribution outputs.
- **Acceptance / rollback:** Exact authorized historical inputs and outputs with fewer measured duplicate queries. Defer or revert reuse if identity/cutoff compatibility cannot be proven. Track the existing historical issue separately from performance work.

### O19 — Reuse compatible immutable bond preparation within a scenario request

**Workflow and evidence.** [BondPortfolioRiskService](../../src/Meridian.Instruments/FixedIncome/BondPortfolioWorkflowServices.cs) evaluates a baseline and multiple shocks through repeated bond calculations. [BondAnalyticsService.CalculateCoreAsync](../../src/Meridian.Instruments/FixedIncome/BondAnalyticsService.cs) prepares validated schedules and related evidence. Reuse is a hypothesis; active bond scenario work overlaps this surface, so implementation is deferred.

- **Optimization / smaller alternative:** Pin compatible immutable terms/calendar/schedule inputs once per scenario request while keeping valuation state independent. The smaller alternative is reusing one validated schedule only where all identity/version conditions match.
- **Expected effect:** Fewer schedule generations and reference resolutions across related shocks; scenario-dependent arithmetic still runs independently.
- **Risk / effort / maintenance:** Medium–high effort and maintenance with high financial risk. Preserve terms revisions, calendars, known-at evidence, account quote sources, units, model settings, and decimal/rounding contracts.
- **Measurement:** Count schedule/resolution calls and measure allocations/duration for realistic portfolios and shocks; compare exact cashflows, prices, yields/risk outputs, and evidence identities.
- **Acceptance / rollback:** Reuse only demonstrably compatible immutable inputs with identical outputs and measured benefit. Revert any cross-scenario/account contamination; do not modify overlapping active work in this batch.

### O20 — Scope retained accounting report-package persistence

**Workflow and evidence.** [AccountingReportPackageService.ReadPackages / SavePackageAsync / SavePackagesAsync](../../src/Meridian.FinancialOperations/AccountingClose/AccountingReportPackageService.cs) synchronously reads/deserializes a whole archive under a gate and serializes the whole array on saves. Retained-history scaling is unmeasured. Existing malformed-JSON handling that returns an empty population is a separate correctness concern, not permission to discard history.

- **Optimization / smaller alternative:** Evaluate immutable per-package payloads plus a small atomically published scope index. The smaller change is reusing one already authorized archive read within an operation.
- **Expected effect:** Scoped reads and bounded updates can avoid rewriting unrelated retained packages; extra files/index/recovery work must be included in the comparison.
- **Risk / effort / maintenance:** Medium–high effort and maintenance, substantial persistence risk. Preserve certified immutability, tenant/account isolation, all historical revisions, exact bytes/hashes where contracted, and restart publication semantics.
- **Measurement:** Use 100/1,000/10,000 retained packages; record read/write bytes, lock duration, allocation/peak memory, and recovery behavior across injected publication failures.
- **Acceptance / rollback:** Identical authorized history and certification evidence after restart, with a meaningful measured reduction. Keep old retained evidence recoverable through any migration; revert on partial index/payload publication or lost history. Resolve malformed-input behavior separately.

### O21 — Capture one exact journal-period population per statement build

**Workflow and evidence.** [LedgerFinancialStatementBuilder.BuildForPeriod](../../src/Meridian.Ledger/LedgerFinancialStatementBuilder.cs) calls cash-flow, partners-capital, and income helpers that each select period entries from `ledger.Journal`. Repeated scans are confirmed; their runtime importance relative to arithmetic and serialization is unmeasured.

- **Optimization / smaller alternative:** Capture one ordered exact period population for the build, or use an existing bounded journal range contract where available. The smaller alternative is a request-local array shared only by these compatible helpers.
- **Expected effect:** Fewer full-history traversals for a narrow reporting period. The extra period array may increase peak retention; measure that cost.
- **Risk / effort / maintenance:** Small–medium effort, low maintenance, medium financial risk. Preserve start-exclusive/end-inclusive rules where applicable, journal order, dimensions, decimal rounding, and provenance.
- **Measurement:** Extend [LedgerReportPackProvenanceBenchmarks](../../benchmarks/Meridian.Benchmarks/LedgerReportPackProvenanceBenchmarks.cs) with multiyear journals and short report periods. Compare exact report artifact hashes and independently established totals alongside scan counts, allocation, and time.
- **Acceptance / rollback:** Identical artifacts and period populations with meaningful measured work reduction. Revert if period-boundary/order semantics differ or materialization costs more than the avoided scans.

### O22 — Index reconciliation history within one authorized run

**Workflow and evidence.** [AccountCashReconciliationService.RunAsync](../../src/Meridian.FinancialOperations/Reconciliation/AccountCashReconciliationService.cs) scans scoped history and recomputes source/tolerance identities while holding the operation lease. Repeated work is source-visible; whole-history persistence may dominate total time and must be measured.

- **Optimization / smaller alternative:** Build one request-local index for source/version digests, latest heads, and relevant cases. The smaller change is reusing a single computed digest within the same run.
- **Expected effect:** Fewer repeated scans/hashes while preserving every historical binding check; no persistent cache is required.
- **Risk / effort / maintenance:** Medium effort and maintenance with medium financial risk. Inspecting only the newest version is unsafe because prior source rebinding must still fail. Preserve account scope, tolerances, case ordering, idempotency, and failure evidence.
- **Measurement:** Run deterministic histories of 250/2,500/25,000 cases/runs as appropriate; count scans/hashes and measure lease time, persistence bytes, memory, and output cases.
- **Acceptance / rollback:** Identical cases and every historical refusal with reduced measured work. Revert on missed rebinding, changed source identity, or negligible benefit after persistence costs are included.

### O23 — Share bounded immutable replay input across compatible backtest variants

**Workflow and evidence.** [BatchBacktestService.RunSingleBacktestAsync](../../src/Meridian.Backtesting/BatchBacktestService.cs) creates an engine for each parameter run, with separate capture/replay of the same requested file window. Capture is currently scoped within a run. Repeated physical I/O and preparation across a sweep need measurement; operating-system caching may already absorb part of the cost.

- **Optimization / smaller alternative:** Reuse a bounded immutable captured input artifact across compatible sweep runs. The smaller alternative is one normalized immutable input preparation with explicit lifetime, before introducing in-memory sharing.
- **Expected effect:** Less repeated archive discovery/read/normalization across variants, balanced against retained input memory and coordination cost.
- **Risk / effort / maintenance:** High effort/risk and medium–high maintenance. Strategy, indicator, portfolio, fill, journal, and result state must stay independent; preserve price basis, timing/cutoffs, event ordering, and child journal scopes. PR #4122's final-metrics work is separate.
- **Measurement:** Compare actual files/bytes read, preparation duration, peak memory, and deterministic financial results for sequential and concurrent variants. Cancel one run without contaminating another.
- **Acceptance / rollback:** Independent runs produce identical outputs and failures while sharing only proven immutable inputs; resources remain bounded and reclaimable. Revert cross-run state contamination or increased peak memory without useful total-work savings.

### O24 — Reuse validated retained-ledger evidence inside one operation

**Workflow and evidence.** [ReportingRetainedLedgerPopulationValidation.Validate](../../src/Meridian.Reporting/ReportingRetainedLedgerPopulationValidation.cs) and [ReportingLedgerPopulationSnapshot.Restore / Replay](../../src/Meridian.Reporting.ReadModels/ReportingLedgerPopulationSnapshot.cs) hash/parse/deserialize retained populations. These operations exist, but a consumer trace is required before claiming duplicate validation of the same population within one operation.

- **Optimization / smaller alternative:** Reuse a verified immutable typed population within one authorized operation when identity, revision, and lifetime are explicit. The smaller first step is recording hash/parse counts at relevant call boundaries.
- **Expected effect:** Avoid repeated decoding of identical retained evidence if the trace proves repetition; do not remove validation at independent trust boundaries.
- **Risk / effort / maintenance:** Medium effort/maintenance and high evidence-integrity risk. A mutable DTO is not a safe cache key or verified immutable object; account scope, content hash, revision, and boundary authority remain part of the contract.
- **Measurement:** Extend retained-evidence fixtures with 10,000/100,000 journals, count parses/hashes, and measure retained memory. Include malformed, tampered, wrong-scope, and changed-revision populations.
- **Acceptance / rollback:** All independent boundary checks remain enforced, malformed evidence fails identically, and exact financial outputs/provenance remain unchanged. Revert any validation bypass or reuse whose maintenance/retention cost exceeds measured savings.

## Supporting developer-workload resource management

### O25 — Share immutable snapshot payloads after complete fresh reads

**Concurrent-work reconciliation.** At publication, #4151 and #4153 contained independently developed supporting fixes for this same blocker. This batch adopts #4153's exact production implementation at `4ef77e7f987b9af40a36d2cc721a07b89bd9ba0e`, with `prior`/latest-snapshot reuse, and retains complementary independent measurements and tests. Its two orchestration/late-rollback scenarios are reused. This is a shared prerequisite; integrate one implementation after whichever PR lands first, without importing either financial feature. The final values below measure the adopted source, and earlier samples remain separately retained.

**Workflow and evidence.** Required documentation/browser generation uses [run-maintained-generation.snapshot and run_generation](../../build/scripts/run-maintained-generation.py) to retain source bytes for protection checks, convergence, and rollback. The baseline allocates a fresh payload for every visible file on every capture, including unchanged files whose previous maps remain live. During this review, an actual generation attempt over approximately 300.6 MB of snapshot input terminated with exit 247 after an observed maximum child RSS of 906,896 KiB. That observation motivated a focused experiment; it does not isolate every cause of the termination or prove that this change alone makes the entire generation pipeline fit.

- **Optimization / smaller alternative:** Supply an optional previous snapshot map. Read every current file fully, compare its fresh bytes exactly with the prior payload at the same path, and reuse that immutable `bytes` object only when equal. Return a separate map and retain the original `before` map as complete authoritative rollback evidence. The smaller alternative is the reproducible probe plus an explicit resource-envelope finding, without changing snapshot behavior; reducing captures or retaining only hashes would weaken this contract and was not selected.
- **Measured effect / expected scope:** The unchanged synthetic fixture shows substantially reduced Python-traced retained and peak memory, while every fresh read remains. The extra work is an exact equality comparison after reading; a transient fresh payload is still required. Changed files retain distinct payloads, so savings depend on how much content stays equal across live snapshots. These measurements concern developer generation, not Meridian application latency, financial calculations, or process-wide RSS reduction. Do not combine them with O01's gains.
- **Risk / effort / maintenance:** Small implementation effort and low maintenance; material governance/recovery risk if reuse obscures changes or alters retained evidence. Preserve fresh read failures, same-length changes with restored timestamps, additions/deletions, symlink refusals, file-mode checks, fixed-point limits, the producer catalog, output-policy authority, hooks, and the generation stamp. No metadata-only shortcut, policy relaxation, validation bypass, or change to rollback ownership is permitted.
- **Measurement:** [run-generation-snapshot-probe.py](../../benchmarks/run-generation-snapshot-probe.py) loads the actual snapshot module and uses a real temporary Git index with 96 deterministic files of 512 KiB each, four simultaneously retained maps, and five serial repetitions. Setup, collection before each repetition, and complete byte verification of every retained map are outside measurement. Files are unchanged and warm. A delegating `Path.read_bytes` wrapper counts real calls/bytes only during snapshot calls. `tracemalloc` measures Python-traced current/peak bytes, not native Git memory, filesystem cache, cumulative allocation, or process RSS. The companion report owns raw samples and exact commands.
- **Acceptance / rollback:** Require byte-identical complete maps and unchanged fresh-read coverage, with materially lower retained memory for repeated unchanged snapshots. The [existing generation test suite and added snapshot regressions](../../tests/scripts/test_run_maintained_generation.py) cover fresh-read reuse, changed bytes despite restored timestamps, read failures, additions/deletions, retained prior maps, and the established protection/convergence behavior. Record actual execution in the companion report. Revert if original rollback evidence changes, any current read/authority check is bypassed, or the memory benefit disappears under a representative workload. No timing assertion or reliable speedup claim follows from these five noisy samples.

| Controlled fixture metric | Baseline | Optimized | Interpretation |
| --- | ---: | ---: | --- |
| Traced bytes retained after four snapshots | 201,381,712 | 50,377,264 | 151,004,448 fewer retained traced bytes |
| Median traced peak bytes | 201,388,728 | 51,432,922 | 149,955,806 lower median traced peak |
| Fresh file-read calls | 384 | 384 | Full read coverage preserved |
| Fresh file-read bytes | 201,326,592 | 201,326,592 | No I/O volume reduction claimed |
| Unique retained payload objects | 384 | 96 | Equal immutable payloads shared across separate maps |
| Median elapsed seconds | 0.229804 | 0.157515 | Insufficient evidence of a reliable speedup |
| Elapsed range, seconds | 0.201611–0.718400 | 0.155955–0.379151 | Large overlapping variability; no wall-clock budget |

## Coverage of the requested investigative passes

Coverage here means source investigation and a concrete measurement direction. It does not imply that every area was profiled or changed.

| Pass | Evidence / opportunities | Remaining measurement boundary |
| --- | --- | --- |
| A — Application startup | O14 readiness timing; O15 configuration preparation | Cold/warm startup and first useful interaction need a dedicated host harness |
| B — Dependencies and initialization | O15 composition reads; O16 partial-init lifecycle | Trace actual graph construction by application mode before deferring any service |
| C — Database | O07 artifact commands; O18 reference lookup counts | Representative PostgreSQL fixtures, plans, contention, and transaction timings are required |
| D — Storage architecture | O01 audit reads; O02 archive partitions; O05/O06 catalog; O20 package storage | Preserve unknown layouts, atomic generations, and retained evidence |
| E — Historical processing | O04 bounded scheduling | Provider simulations must preserve completeness, identity, and throttling semantics |
| F — Streaming/event pipelines | O08 dedup capacity; O05 explicitly dormant catalog sink | No live-stream gain is claimed; retain ordering, backpressure, and per-event evidence |
| G — Memory | O01 whole-log retention; O06 copies; O10 projections; O13 matrices; O25 generation payloads | Attribute retained/peak memory as well as allocation; O25 traced bytes are a separate developer workload |
| H — Research/backtesting | O23 immutable inputs; O24 retained evidence | Measure independent variants; preserve existing portfolio caches and child scopes |
| I — Financial calculations | O17 formulas; O18 NAV; O19 bonds; O21 statements | Independent exact results and decimal/rounding contracts gate every change |
| J — Portfolio/ledger | O20 packages; O21 journal periods; O22 reconciliation; O24 replay | Preserve sequence, idempotency, tenant/account scope, and recovery |
| K — Reporting | O07 artifacts; O13 exports; O17/O20/O21/O24 | Include output generation, provenance, retained bytes, and missing-information semantics |
| L — Caching/invalidation | O06 ownership; O10/O11 scope; O18/O19/O24 immutable reuse; O08 retention; O25 exact-byte reuse | Explicit identity/revision/lifetime; O25 rereads every file and retains independent maps; no persistent cache of mutable authority |
| M — Async/cancellation | O01 finite reads; O03 discovery; O04 workers; O16 startup | Coordinated cancellation tests and resource disposal, not timing sleeps |
| N — WPF | O12 notifications; O16 startup; O01 consumer wiring defect | Windows interaction and lifecycle validation are needed; Linux stubs are insufficient |
| O — Web | O09 holdings; O10 projections; O11 requests; O13 export | Browser traces, accessibility, and exact loading/partial/error states |
| P — Background coordination | O04 acquisition; O08 compaction/retention; O16 initialization; O23 sweeps | Measure foreground interference before setting priorities; retain existing leases/limits |
| Q — Scale/resource limits | O03 tree size; O04 universe size; O07 artifact count; O08 identities; O20/O22 histories; O25 retained generations | Measure practical local limits; distinguish generation-process RSS from focused traced allocations; no distributed infrastructure proposed |
| R — Observability | O08 bounded aggregate diagnostics; O14 readiness timing | Bounded labels, low overhead, and no sensitive payloads |
| S — Architectural subtraction | O05 publications; O06 copies; O10/O13 projections; O17/O21/O24 repeated preparation; O25 duplicate payload retention | Remove proven redundant retention/work while preserving full fresh reads, validation, and rollback authority |
| T — Regression protection | O01 finite-snapshot and integrity fixtures; O03 work counts; O07 command counts; O09 DOM counts; O14 milestones; O25 byte/read/ownership checks | Reuse benchmark infrastructure and stable structural assertions; retain generation protection/convergence tests; avoid CI wall-clock gates |
| U — Integrated financial reuse | O18 references; O19 schedules; O23 captured input; O24 verified evidence | Compatibility must include financial semantics, authorization, evidence revision, and ownership |

## Selection and follow-up boundary

The primary selected improvement is audit verification with bounded input retention, an explicit finite opened-generation contract, and independent integrity/cancellation/ownership regressions. Consumer reachability is documented, and the WPF construction defect is a separately identified correction. O25 is a supporting memory improvement for the required generation workflow, selected after an actual run was killed and a controlled experiment demonstrated duplicate retained payloads. It preserves full fresh reads and exact comparisons, original rollback authority, protection rules, producers, fixed-point behavior, and stamp semantics. Its measured memory effects are separate from application performance and establish no reliable timing speedup. The companion report determines whether the before/after evidence meets each implementation contract and records what actually ran; no policy or hook bypass is part of either change.

The remaining entries are not implementation commitments. Before selecting a follow-up, confirm its consumer and workstream ownership, collect its proposed baseline, define financial invariants, and choose the smallest measured change. In particular, do not activate the dormant catalog sink for the purpose of claiming a benchmark gain, add database indexes without query/write evidence, memoize historical valuations before resolving their time semantics, or infer UI responsiveness from compilation.
