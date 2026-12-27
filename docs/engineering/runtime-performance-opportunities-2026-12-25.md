# Runtime performance opportunity portfolio

**Status:** draft; decision record for the measured curve-valuation batch

**Owner:** core-team

**Evidence date:** 2026-12-25 America/Phoenix

**Reviewed baseline:** [`7760d0cbee597a4528cc563332a8017d71e6487e`](https://github.com/rodoHasArrived/Meridian-main/commit/7760d0cbee597a4528cc563332a8017d71e6487e) (`origin/main`)

**Lifecycle:** retain as a dated investigation; refresh source and overlap evidence before selecting deferred work

## Purpose and evidence boundary

This portfolio consolidates independent financial, research, UI, storage and application investigations into 23 distinct opportunities. The [companion implementation and measurement report](runtime-curve-performance-2026-12-25.md) owns the environment, exact commands, datasets, repetitions, raw measurements, selected contract, financial regression evidence and local validation. The draft pull request records final publication checks and the remote head. This document records the selection rationale and deferred opportunities. Document ingestion is excluded.

Source inspection confirms the operations described below. It does not establish their contribution to production latency. The selected actual F# curve-discounting baseline allocated **418,560,000 bytes for the 1,000-instrument × 120-payment probe**. That is a complete synthetic workload observation, not a production capacity claim or a measurement of allocations attributable exclusively to sorting. O01 now has a [controlled before/after comparison][curve-results]; the companion report explains its methodology, results and limitations. The other 22 candidate effects remain unmeasured hypotheses.

The selected implementation is **O01's allocation-free bracket scan in the existing curve lookup**. A prepared evaluator is a larger alternative, with snapshot ownership and consumer integration costs. No cross-request cache, new financial arithmetic, retained-record format, database index or background service is selected. Deferred opportunities are investigation candidates, not committed implementation scope.

All source links below are pinned to the reviewed commit. Preserve applicable authorization, decimal operation order, missing-information semantics, deterministic ordering, cancellation, complete validation and historical evidence in every candidate. Benchmark fixtures must be synthetic and isolated from production databases and real financial accounts. Compare complete before/after workloads and account for new parsing, indexing, preparation, storage and maintenance costs; overlapping savings cannot be added together.

## Existing mechanisms and coordination boundaries

| Area | What the reviewed baseline already does | Consequence for this investigation |
| --- | --- | --- |
| Startup and initialization | [Workstation startup][workstation-start] measures host `StartAsync`. [DatabaseStartupPlan][database-startup] validates identities and cycles, then honors initializer dependencies. Recent reviewed startup work includes [#4777](https://github.com/rodoHasArrived/Meridian-main/pull/4777). | Do not claim startup instrumentation is absent or parallelize dependent schema work. O16 concerns the outer timing boundary. |
| Retained holdings studies | The [backtesting README][backtest-readme] documents one-file summary projection, a host-wide two-file gate and a 64 MiB file limit for kept-study listing. [WriteOnceJsonStore.ProjectAsync][write-once] already provides a reusable projection mechanism. | The earlier kept-study listing finding is solved at this baseline. O02 concerns the separate margin-stress consumer that still retains full records. |
| Research inputs and attribution | [StudyReplayInputs][study-inputs] reuses study-local daily bars with a 500,000-bar budget and sealed-source identity. [BacktestMetricsEngine][backtest-metrics] builds symbol lookups. Reviewed work includes [#4749](https://github.com/rodoHasArrived/Meridian-main/pull/4749). | O19 addresses the measured-if-needed fallback beyond that budget; it does not recreate existing sharing or attribution indexing. |
| Ledger and financial reads | [Reporting snapshots][ledger-snapshot] bind book authority, period, journals and related history to one read-only repeatable-read transaction. Recent reviewed batched/scoped ledger and bank/journal work includes [#4710](https://github.com/rodoHasArrived/Meridian-main/pull/4710), [#4813](https://github.com/rodoHasArrived/Meridian-main/pull/4813), [#4820](https://github.com/rodoHasArrived/Meridian-main/pull/4820), [#4788](https://github.com/rodoHasArrived/Meridian-main/pull/4788), [#4863](https://github.com/rodoHasArrived/Meridian-main/pull/4863) and [#4852](https://github.com/rodoHasArrived/Meridian-main/pull/4852). | Preserve snapshot and scope guarantees. Old unscoped/full-history recommendations require fresh evidence rather than automatic repetition. |
| Acquisition and replay | [HistoricalBackfillService][backfill-workers] uses fixed workers over a sorted symbol array. [JsonlReplayer][replayer] bounds admitted sorts and I/O handles, with 64 KiB spool buffers and striped source locks. | A previous task-per-symbol recommendation is obsolete. Generic bounded replay is not a new opportunity. |
| Durable streaming | [DurableStreaming policy][pipeline-policy] uses wait-based backpressure. [PersistentDedupLedger][dedup] already has compact identities, weak event-key caching and asynchronous compaction; reviewed related work includes [#4832](https://github.com/rodoHasArrived/Meridian-main/pull/4832). | State the actual policy in any throughput test. O15 measures the remaining live-identity memory envelope without weakening deduplication. |
| Financial tables | [WPF dense grids][wpf-grid] already enable recycling virtualization. [Web dense tables][web-table] already support row windowing and a nonvirtual DOM-row guard. Workbook export already loads its library lazily. | Investigate actual consumers, notification volume and browser export preparation. Do not claim that enabling a flag proves responsiveness. |

Known active overlap boundaries from the review are [#4860](https://github.com/rodoHasArrived/Meridian-main/pull/4860) (order durability, feed reconnect, historical paging and WPF blotter), [#4894](https://github.com/rodoHasArrived/Meridian-main/pull/4894) (Security Master rebuild, account-break and provenance reads), [#4873](https://github.com/rodoHasArrived/Meridian-main/pull/4873) (archive conversion), and [#4889](https://github.com/rodoHasArrived/Meridian-main/pull/4889) (Parquet precision). These are review-time coordination facts, not permanent claims about PR status. Refresh the overlap before selecting O11, O12, O18, O20 or O23; this batch changes none of those paths.

## Ranked next decisions

Ranking considers consequential user work, source reachability, evidence strength, likely resource savings, implementation effort and financial risk. Only O01 has measured before/after evidence in this batch. Positions 2–6 are priorities for controlled experiments, not measured performance winners. Position 7 is preventive capacity work rather than a promised speedup. Effort and maintenance are relative engineering estimates, not delivery commitments.

| Rank | Opportunity | User impact and evidence | Confidence / financial risk | Effort / recurring maintenance | Decision |
| --- | --- | --- | --- | --- | --- |
| 1 | O01 — Curve lookup | Actual pricing consumer repeatedly prepares the same pillars; controlled comparison measures complete-workload duration and allocation. | High source and measured evidence; medium risk from exact decimal and duplicate-date semantics. | Small / low for the scan. | Selected; companion report owns acceptance evidence and validation. |
| 2 | O02 — Margin-stress listing | Up to 5,000 full run records stay live to produce at most 500 visible summaries. Existing projection machinery makes a narrow experiment feasible. | High source confidence; impact unmeasured; medium scope/validation risk. | Small–medium / low. | Measure rich retained runs and concurrent listing before changing it. |
| 3 | O03 — Catalog copies | Every SQL catalog preparation reaches JSON serialization/deserialization for detached entries. | High reachability confidence; impact unmeasured; medium ownership/schema risk. | Small–medium / low with property coverage. | Measure copying and complete queries; prefer narrow typed copies. |
| 4 | O04 — Authorized strategy hydration | Portfolio studies discard an authorized hydrated run and request it again. | High source confidence; evidence-size-dependent impact; medium authorization risk. | Small–medium / low. | Measure actual archive reads and use the same authorized object. |
| 5 | O05 — Exact numeric export sorting | Exact numeric parsing occurs repeatedly inside comparison sorting. | High source confidence; impact unmeasured; medium ordering risk. | Small–medium / low. | Compare source ordinals and exact export bytes before retaining prepared keys. |
| 6 | O06 — Report grouping allocation | Dimension dictionaries are created per input row even when a group already exists. | High source confidence; cardinality-dependent impact; medium key/lineage risk. | Medium / low–medium. | Measure complete grids, including normalization and high-cardinality cases. |
| 7 | O07 — Mixed-workload resource envelope | Independent query, replay and maintenance limits do not establish a process-wide resource budget. | High source confidence; contention unmeasured; medium–high coordination risk if changed. | Medium for evidence, higher for admission / low–medium. | Preventive experiment first; do not install a speculative scheduler. |

## Investigative-pass coverage

This is a source-coverage map, not a claim that every subsystem was profiled. A referenced runtime observation is limited to the selected curve probe; all other runtime conclusions remain open.

| Pass | Evidence and existing mechanism | Candidate / measurement boundary |
| --- | --- | --- |
| A — Application startup | [Outer startup phases][startup] and [host start/lifetime][workstation-start]. | O16; cold/warm first interaction was not measured. |
| B — Dependency and initialization efficiency | [Database dependency plan][database-startup] and [storage service registration][storage-registration]. | Existing ordering and lifetimes must remain; no expensive-DI-graph profile was obtained. |
| C — Database performance | [Artifact transaction commands][artifact-catalog], [repeatable-read ledger source][ledger-snapshot] and [DuckDB catalog preparation][duckdb]. | O08/O13; PostgreSQL query plans, contention and network costs are unmeasured. No index selected. |
| D — Storage architecture | [Write-once listing/projection][write-once], [catalog copies][catalog-copy], [IB snapshot reads][ib-results] and [retained-query verification][retained-query]. | O02/O03/O09–O12; I/O and peak-memory effects require fixtures. |
| E — Historical-data processing | [Fixed backfill workers][backfill-workers], [execution history][backfill-log] and [historical query filtering][market-store]. | O12/O14/O19; no provider/live-account acquisition benchmark. |
| F — Streaming and event pipelines | [Wait backpressure][pipeline-policy], [deduplication ledger][dedup] and [pending orders][pending-orders]. | O15/O18; live throughput, ordering latency and overload behavior unmeasured. |
| G — Memory management | Full margin records, catalog JSON copies, report row dictionaries and retained export representations. | O02/O03/O06/O09; source confirms allocations, not a process leak. |
| H — Research and backtesting | [Study-local inputs][study-inputs], [portfolio study reads and CPU work][portfolio-study] and [participation order selection][participation]. | O04/O18/O19/O22; preserve per-run state isolation. |
| I — Financial calculations | [Curve lookup][curves] and actual [F# discount consumer][fixed-income]. | O01 measured baseline allocation; exact decimal behavior governs acceptance. |
| J — Portfolio and ledger | [Authorized ledger snapshot][ledger-snapshot] and [retained strategy study][portfolio-study]. Account-break reads overlap #4894. | O04/O22; large journal, lot and reconciliation query performance unmeasured here. |
| K — Reporting | [Grid aggregation/formulas][report-grid], [reference enrichment][report-generation], [artifact persistence][artifact-catalog] and [exact export sorting][query-export]. | O05/O06/O13/O17/O23; totals, warnings and provenance remain contractual. |
| L — Caching and invalidation | [StudyReplayInputs][study-inputs] binds reuse to source identity; raw curve collections can change between calls. | O01 adds no cache; O19 requires explicit immutable evidence ownership and correction handling. |
| M — Async operations and cancellation | [Archive discovery][archive-files], [portfolio-study CPU loops][portfolio-study] and [serial enrichment][report-generation]. | O11/O22/O23; cancellation timing remains unmeasured. |
| N — WPF responsiveness | [Position replacement][wpf-portfolio], [retained amount rows][wpf-amounts] and [existing grid virtualization][wpf-grid]. | O20; no Windows interaction or dispatcher trace was performed. |
| O — Web responsiveness | [Table export preparation][web-export], [workbench export interaction][web-workbench] and [existing table windowing][web-table]. | O21; browser long tasks, bundle effects and peak heap unmeasured. |
| P — Background coordination | [Per-query limits][duckdb], [maintenance concurrency][maintenance] and [archive job concurrency][archive-maintenance]. | O07; no combined-workload capacity claim. |
| Q — Scalability and limits | Margin read cap 5,000; study bar budget 500,000; independently bounded query/replay sessions. | O02/O07/O15/O19; limits are contracts or safeguards, not hardware capacity estimates. |
| R — Operational observability | Existing startup phase logs and deduplication/maintenance mechanisms. | O15/O16; add only bounded diagnostics needed for the stated experiment. |
| S — Architectural subtraction | Repeated sort/materialization, JSON copying and duplicate authorized hydration are removable work. | O01/O03/O04; compare subtraction with preparation/caching before adding infrastructure. |
| T — Regression protection | [FinancialModelBenchmarks][financial-benchmarks], [ledger report benchmarks][ledger-benchmarks] and existing replay benchmarks already cover related seams. | Extend representative workload coverage; companion report owns new equivalence/allocation evidence. No fragile wall-clock CI gate. |
| U — Integrated opportunities | Shared immutable inputs and authoritative objects can be reused within one authorized study or lookup boundary. | O01/O04/O19; do not share mutable simulations or financial authority across accounts. |

## Opportunity contracts

### O01 — Remove repeated curve sorting from actual valuation

**Workflow and evidence — measured comparison, source-confirmed mechanism.** ALM, arrangement valuation, scenario repricing and fixed-income cash-flow discounting use [SecurityCurveRules][curves] (`ValueAt`, lines 293–328; rebasing, 339–353). Every baseline lookup stably sorts and allocates the points. [FixedIncome.Discount][fixed-income], lines 64–94, calls the factor for every payment. The baseline complete-workload allocation is recorded above; [comparative results][curve-results] and the companion report establish the measured effect without claiming universal production performance.

**Proposal / smaller alternative.** Select the smallest complete change: find the same first/last and adjacent pillars in one allocation-free scan through the existing API. A larger alternative prepares an owned, request-local immutable snapshot once per valuation; it adds lifecycle and integration costs and is deferred. A still narrower leading-date fast path would retain most repeated preparation and must preserve malformed-input behavior.

**Expected effect / risks / cost.** Reduce sorting CPU and temporary allocations without retained state or storage. Financial risk is medium: preserve stable duplicate-date selection, unknown-kind fallback, null elements, missing versus zero, signed factors, rebasing, exact decimal expression order and overflow even at an exact knot. Effort small; maintenance low.

**Method / acceptance / rollback.** Measure the actual F# consumer with fixed synthetic curves, payments and scenarios, including single-lookup/small inputs; report raw allocation, GC, CPU and duration variability. Require independent hand expectations, exact decimal-bit differential cases, mutable-input visibility and isolation. Retain only for meaningful complete-workload benefit; revert any financial/exception divergence or unjustified small-input regression. Detailed contract and validation remain in the companion report.

### O02 — Project margin-stress summaries without retaining full history

**Workflow and evidence — hypothesis.** The [margin store][margin-store], lines 22–44, loads up to 5,000 complete records and sorts them by execution time. The [scenario service][margin-service], lines 85–104, filters ownership, takes 500 and projects summaries. [WriteOnceJsonStore][write-once], lines 107–130, first chooses files by modification time. Rich baselines, scenario results and proposals remain resident until projection.

**Proposal / smaller alternative.** Reuse the existing one-file projection mechanism to retain detached summaries plus the ownership facts needed for filtering. Smaller: deserialize and validate one complete record at a time, immediately reduce it to a summary, and retain the existing population/order logic before considering selective JSON parsing.

**Expected effect / risks / cost.** Lower peak memory for long histories; file reads and complete validation still cost time. Medium ownership/validation risk; small–medium effort, low maintenance. Preserve the 5,000-file selection, execution-time ties, all-owner authorization, unreadable accounting and exact reopen/verification behavior. The current service discards the unreadable count; exposing it is a separate behavior change. A new file-size rejection policy also needs a separate contract.

**Method / acceptance / rollback.** Measure 100/1,000/5,000 rich synthetic runs, mixed owners, unreadable files and concurrent listings. Require identical visible 500 summaries, source population, order and cancellation outcomes with lower peak memory. Revert incomplete validation, scope leakage, silently changed retention membership or insignificant benefit.

### O03 — Replace catalog JSON round trips with detached typed copies

**Workflow and evidence — hypothesis.** SQL workbench preparation reaches [SearchFiles][catalog-search], lines 541–606, which clones every selected entry through [JSON serialization/deserialization][catalog-copy], line 257. [DuckDbQueryService][duckdb], lines 60–64 and 199–208, requests the whole catalog before every query. The registered service and workbench endpoint make this a reachable consumer.

**Proposal / smaller alternative.** Use an exact detached typed copy of [IndexedFileEntry][catalog-entry], whose scalars/strings and mutable metadata dictionary need ownership preservation. A narrow immutable SQL projection is another option. Smaller: replace only `SearchFiles` entry copies, leaving durable publication/persistence cloning untouched.

**Expected effect / risks / cost.** Less JSON text, parsing and allocation; no reduction in catalog membership or persistent size. Medium risk from aliasing or omitted future properties. Effort small–medium; maintenance low with a property-coverage test.

**Method / acceptance / rollback.** Compare 1,000/10,000/100,000 rich entries and full `SELECT COUNT(*) FROM meridian_files` calls. Preserve every serialized value, null/empty metadata, search membership and detached mutations. Report copy-only and full-query results separately. Revert aliasing, schema omissions or savings too small to justify copy maintenance.

### O04 — Reuse each authorized retained strategy run

**Workflow and evidence — hypothesis.** [Portfolio study preparation][portfolio-study], lines 88–97, checks accessibility then loads the same run again. [StrategyRunReadService][strategy-read], lines 233–239 and 457–464, already obtains it through [GetVisibleRunAsync][strategy-repository], lines 223–232. [StrategyRunStore][strategy-store], lines 279–307, refreshes history and hydrates/verifies an archived ledger on each call.

**Proposal / smaller alternative.** Return and reuse the same scoped authorized retained object. Smaller: an internal helper for this one consumer, retaining public accessibility APIs. No cross-request cache is required.

**Expected effect / risks / cost.** Remove one history refresh/archive hydration per selected archived run; real savings depend on evidence size. Medium authorization risk; small–medium effort, low maintenance. Preserve legacy visibility and indistinguishable missing/foreign responses; authorization must apply to the exact object used in calculation.

**Method / acceptance / rollback.** Use a repository call-count fixture plus 2- and 8-run studies with real synthetic archive files and growing journal histories. Measure reads, bytes, allocations and full-study duration. Require one authoritative read per run, retained verification and identical financial/scope/cancellation outcomes. Roll back access broadening or negligible real savings.

### O05 — Prepare exact numeric export sort keys once

**Workflow and evidence — hypothesis.** [Retained SQL export][query-export], lines 75–85 and 125–151, repeatedly classifies numeric types and parses operands into `BigInteger`/scale inside its comparator, including regex, mantissa and exponent work.

**Proposal / smaller alternative.** Prepare request-local exact keys once per selected-row value and reuse them in the existing comparison. Smaller: classify the numeric column once. Preserve the existing pairwise rule: when either operand cannot parse, comparison falls back to ordinal text; a new numeric/non-numeric partition is a behavior change.

**Expected effect / risks / cost.** Reduce repeated parsing as row counts rise without floating-point conversion. Medium ordering risk; small–medium effort, low maintenance. Retain null placement, ascending/descending behavior and original source-ordinal ties.

**Method / acceptance / rollback.** Compare 10,000/100,000 rows with DECIMAL(38), large integers, exponent strings, duplicates, malformed strings and nulls. Assert identical sorted source ordinals and exported text, and measure complete export CPU/allocation including key construction. Revert any order divergence; mixed-value comparator corrections belong in a separate reviewed change.

### O06 — Materialize report dimensions only for new groups

**Workflow and evidence — hypothesis.** [ReportWriterGridEngine][report-grid], lines 279–297, creates row/column dictionaries per pivot input; 312–337 creates aggregate dimension dictionaries before group lookup; 402–418 repeats pivot-column discovery dictionaries. Normalization at 992–1017 already copies each input row.

**Proposal / smaller alternative.** Build equivalent keys directly from normalized rows and create dimension dictionaries only for new groups/columns. Smaller: optimize aggregate grids first and retain pivot discovery unchanged.

**Expected effect / risks / cost.** Reduce allocations when many rows collapse into few groups. Medium risk from dimension normalization, key collisions, blank values, order, lineage and warning counts. Effort medium; maintenance low–medium.

**Method / acceptance / rollback.** Measure full `RenderGrids` at 100,000/1,000,000 rows, 2–5 dimensions and both low/high group cardinality, including normalization costs. Require exact cells, totals, warnings, lineage and deterministic ordering, with useful allocation savings and no material high-cardinality regression. Revert key machinery that shifts semantics or saves little overall.

### O07 — Establish a mixed-workload resource envelope

**Workflow and evidence — preventive hypothesis.** [DuckDB sessions][duckdb], lines 60 and 302–326, have per-query limits with a default 512 MiB memory setting. [Endpoint request limiting][workstation-endpoints], line 516, is not a global memory budget. [MaintenanceScheduler][maintenance], lines 101–119, [archive maintenance][archive-maintenance], lines 108–115 and 930–941, and replay have separate concurrency controls.

**Proposal / smaller alternative.** Measure interference, then consider shared admission only if evidence warrants it and an explicit fairness policy exists. Smaller: bounded active/waiting-work diagnostics around the expensive operations already present.

**Expected effect / risks / cost.** Establish ordinary-hardware capacity and predictable interaction under load; admission may sacrifice throughput. No speedup is assumed. Medium effort for evidence, higher for coordination; low–medium diagnostic maintenance. Avoid starvation, deadlock and automatic analytic priority over financially consequential work.

**Method / acceptance / rollback.** Combine representative interaction with 1/2/4 synthetic query, replay, backfill and maintenance loads. Record peak memory, queue waits, throughput, cancellation and enough interaction samples for honest percentiles. Accept clear reproducible limits and any justified coordination only with preserved progress/durability. Remove expensive telemetry or revert unfairness and unexplained throughput loss.

### O08 — Load the transient DuckDB catalog through a typed bulk path

**Workflow and evidence — hypothesis.** [DuckDbQueryService][duckdb], lines 197–235, formats nine-column SQL tuples and inserts joined strings in batches of 500 before user queries.

**Proposal / smaller alternative.** Compare the supported typed appender/bulk interface with the existing loop. Smaller: retain insertion unchanged and implement O03 alone. Keep per-request connection isolation and sandbox initialization.

**Expected effect / risks / cost.** Potentially reduce formatting/parsing and temporary strings; it does not reduce catalog population. Medium native-resource/lifecycle risk, medium effort and maintenance. Preserve nulls, dates, large/signed integers, paths, cancellation and error propagation.

**Method / acceptance / rollback.** Use complete service queries at O03's catalog sizes, accounting separately for copying and insertion while reporting one combined end-to-end result. Require identical catalog cells, cleanup and cancellation with useful full-query savings. Revert leaks or dependency-specific complexity unsupported by the gain; do not add overlapping O03 and O08 percentages.

### O09 — Reduce simultaneous representations in retained SQL export

**Workflow and evidence — hypothesis.** [RetainedDataQueryStore][retained-query], lines 121–139, verifies and materializes all rows. [Export construction][query-export], lines 75–105, adds a filtered tuple array, a population of CSV lines and a final joined string. Existing byte/row quotas do not bound expanded object memory to the same size.

**Proposal / smaller alternative.** Avoid unnecessary arrays when unsorted and build CSV through one bounded buffer. Smaller: remove the line collection while retaining the current JSON response contract. Streaming publication needs a separately explicit validation/response contract.

**Expected effect / risks / cost.** Lower total and peak managed memory near quotas, with the verified input and final response still retained. Medium financial-evidence risk and effort; low–medium maintenance. Preserve tenant/company/operator binding, expiry, exact decimal strings, formula escaping, source order and all-or-nothing quota failures.

**Method / acceptance / rollback.** Exercise wide/narrow near-quota populations, filters and sort modes; compare exact CSV with a fixed export time and measure process peak memory/allocation. Require complete verification before publication and identical status/output. Revert partial output, skipped validation or insufficient full-workload savings.

### O10 — Bound Interactive Brokers retained-result query work

**Workflow and evidence — hypothesis.** [JsonFileIBDataResultStore][ib-results], lines 57–104, holds a semaphore while reading, normalizing and indexing the whole snapshot before scoped filtering, sorting and limiting. Upserts at 44–52 also reread/sort/rewrite the population. This is used by the [IB result materializer][ib-materializer].

**Proposal / smaller alternative.** Explore bounded reads or scoped persistence after measuring real population shapes. Smaller: optimize query-only traversal within the existing format and writer contract.

**Expected effect / risks / cost.** Lower allocation and gate occupancy for narrow reads. Medium–high effort and maintenance if persistence changes; medium scope/corruption risk. Preserve duplicate-key refusal, ordinal scope identities, normalization, dates, account filters and atomic visibility. Out-of-scope malformed records cannot be silently ignored when baseline rejects the snapshot.

**Method / acceptance / rollback.** Use 10,000/100,000 cross-tenant records returning 10/100 rows, concurrent upserts, malformed records and restart. Require identical results/refusals, no leakage and worthwhile resource savings. Revert weakened validation, changed keys or visibility races.

### O11 — Prune excluded archive subtrees during cancellable discovery

**Workflow and evidence — hypothesis.** [JsonlArchiveFiles][archive-files], lines 32–51, recursively enumerates all files before excluding internal directories, grouping representations, sorting and materializing. Discovery has no cancellation token.

**Proposal / smaller alternative.** Traverse with cancellation and avoid descending into already-excluded subtrees. Smaller: add deterministic cancellation checkpoints while preserving traversal. Coordinate with archive conversion #4873 before implementation.

**Expected effect / risks / cost.** Less discovery work where excluded recovery/internal trees dominate, and shorter cancellation delay. Small–medium effort; low maintenance. Medium evidence-selection risk: preserve case behavior, logical grouping, ambiguity rejection, publication races and existing symlink/error semantics.

**Method / acceptance / rollback.** Build thousands of valid files with much larger excluded trees; count visited entries/candidates and allocation, and coordinate cancellation without a fragile timing assertion. Require identical ordered candidates/refusals and no modified evidence. Revert any changed candidate population or hidden errors.

### O12 — Skip decoding only provably irrelevant historical partitions

**Workflow and evidence — hypothesis.** [JsonlMarketDataStore][market-store], lines 88–134, filters by symbol path, then decodes events before full selection; general discovery does not prune dates/types. Lines 145–207 preserve corruption and truncated-tail diagnostics.

**Proposal / smaller alternative.** Prune only when authoritative metadata proves non-overlap, retaining unknown/legacy fallback and per-event predicates. Smaller: bounded files-opened/bytes-decoded diagnostics first. Coordinate #4873; filename assumptions alone are inadequate.

**Expected effect / risks / cost.** Less I/O/decompression/parsing for narrow queries over long archives. Medium–high financial completeness risk, medium–high effort and medium maintenance. Late or misplaced records and diagnostic completeness are material constraints.

**Method / acceptance / rollback.** Query multi-year mixed-compression archives with unknown/misleading names, late records, corruption and narrow windows. Require identical observations, identity/provenance and completeness diagnostics while recording bytes and duration. Revert any omission, unsafe metadata trust or negligible reduction in complete query cost.

### O13 — Batch PostgreSQL report-artifact commands

**Workflow and evidence — hypothesis.** [PostgresReportingArtifactCatalog][artifact-catalog], lines 18 and 33–78, permits packages up to 10,000 artifacts and awaits individual inserts inside one transaction. This establishes command structure, not a measured database bottleneck.

**Proposal / smaller alternative.** Evaluate bounded `NpgsqlBatch` using the same SQL and transaction semantics. Smaller: measure current command count/transaction duration and retain the implementation if cheap. No index is proposed without plans and write-cost evidence.

**Expected effect / risks / cost.** Potentially fewer round trips; write volume and index maintenance remain. Medium effort, low–medium maintenance and medium atomicity/retry risk. Preserve tenant scope, hashes, conflict handling, retries and all-or-nothing visibility.

**Method / acceptance / rollback.** Use isolated PostgreSQL fixtures of 1/100/1,000/10,000 artifacts with documented network and connection conditions. Measure actual commands, transaction time, allocations and failure rollback. Require identical retained evidence and useful savings with bounded batch memory. Revert partial commits, retry changes or batch costs outweighing latency savings.

### O14 — Reduce full-history persistence for acquisition outcomes

**Workflow and evidence — hypothesis.** [BackfillExecutionLog][backfill-log], lines 295–335 and 549–570, retains at most 1,000 entries but serializes/writes full history synchronously under its lock. [AutoGapRemediationService][gap-remediation], lines 812 and 865–868, persists initial and terminal outcomes.

**Proposal / smaller alternative.** Evaluate scoped durable execution records or bounded publication with explicit completion acknowledgment. Smaller: measure the current rich-history snapshot; keep it if cost is insignificant. Completion evidence must never become fire-and-forget.

**Expected effect / risks / cost.** Less repeated serialization and lock-held I/O in frequent runs. Medium–high effort and operational/recovery risk, medium maintenance. Preserve outstanding-work priority, retention membership, terminal failure evidence and restart semantics.

**Method / acceptance / rollback.** Measure 1/100/1,000 rich entries, concurrent readers, snapshot bytes, lock occupancy and mutation latency; verify interrupted writes/restart. Accept only equivalent evidence and worthwhile full-workload savings. Revert lost outcomes, stale snapshots or disproportionate persistence complexity.

### O15 — Establish the live deduplication memory envelope

**Workflow and evidence — preventive hypothesis.** [PersistentDedupLedger][dedup], lines 48–65, retains committed identities and prefixes. Lines 1126–1144 use `maxInMemoryEntries` to trigger expired-entry scanning; this is not a hard cap on valid live identities. Existing key/compaction improvements already apply.

**Proposal / smaller alternative.** Extend capacity fixtures across TTL, identity cardinality and compaction; add only bounded aggregate diagnostics if necessary. Smaller: one reproducible benchmark and accurate threshold documentation.

**Expected effect / risks / cost.** Better capacity planning and operational diagnosis; no speedup assumed. Small–medium effort, low recurring maintenance and low risk for measurement. Do not evict valid identities, shorten required retention or expose symbols/accounts as metric labels to satisfy a memory target.

**Method / acceptance / rollback.** Increase unique identities and mix duplicates/reservations, controlled expiry, compaction and restart. Measure retained memory, admission cost and diagnostic overhead. Require identical duplicate guarantees and bounded low-overhead telemetry. Remove burdensome diagnostics; any behavior change needs a separate correctness contract.

### O16 — Distinguish startup readiness from application lifetime

**Workflow and evidence — diagnostic hypothesis.** [StartupOrchestrator][startup], lines 98–102, reports completion after awaiting the runner. [WorkstationModeRunner][workstation-start], lines 58–60, waits for shutdown, while lines 41–52 already time host startup separately.

**Proposal / smaller alternative.** Align the outer readiness metric with existing explicit readiness and retain lifetime separately. Smaller: correct naming/boundary using current lifecycle signals rather than introduce an additional startup framework.

**Expected effect / risks / cost.** Truthful startup diagnosis, not faster startup. Medium integration effort, low maintenance and medium readiness risk. Required configuration, authority, durability and schema checks must finish before readiness; optional work cannot bypass them.

**Method / acceptance / rollback.** Use deterministic host readiness followed by variable application lifetimes; then measure actual cold/warm first interaction. Require longer uptime not to inflate readiness, and distinguish failed/cancelled starts. Revert premature readiness or duplicate conflicting lifecycle metrics.

### O17 — Reuse report formula parsing within one render

**Workflow and evidence — hypothesis.** [ReportWriterGridEngine][report-grid], lines 875–894, constructs evaluators per row/formula; 1345–1379 reparses expressions. Name resolution and skipped-branch behavior at 1494–1619 are part of its financial presentation semantics.

**Proposal / smaller alternative.** Parse each formula once per render into a bounded immutable representation. Smaller: tokenize once or remove repeated literal preparation while retaining the grammar. Avoid a generic replacement expression engine.

**Expected effect / risks / cost.** Potentially lower CPU/allocation on formula-rich detail grids. High semantic risk: names containing hyphens, dependencies, duplicate names, cycles, missing values, decimal overflow and syntax in unselected branches. Effort medium–large; maintenance medium.

**Method / acceptance / rollback.** Render 10,000–100,000 rows with 5–20 formulas spanning arithmetic, totals, safe division and conditionals. Require exact values, unavailable cells and errors against independent examples plus characterizations; include parse setup in the benchmark. Defer/revert if semantics become harder to maintain than the demonstrated benefit warrants.

### O18 — Restrict pending-order scans to the event symbol

**Workflow and evidence — hypothesis.** [BacktestEngine][pending-orders], lines 525–526 and 1055–1093, visits pending orders on each event and skips other symbols. [ParticipationBudget][participation], lines 40–50, also scans all orders before per-symbol priority ordering.

**Proposal / smaller alternative.** Maintain symbol populations tied to stable authoritative order priority. Smaller: cache membership only while the pending population is unchanged, retaining current authoritative lists/reconciliation. Check #4860 overlap before selection.

**Expected effect / risks / cost.** Better event throughput with many symbols/resting orders; little benefit for small strategies. High financial risk from next-bar timing, contingent same-event exclusions, OCO, cancellations, splits/renames and expiry. Effort medium–large; maintenance medium.

**Method / acceptance / rollback.** Use 100–1,000 symbols and 1,000–10,000 resting orders, with quiet and mixed fill/cancel streams. Require identical ordered fills, commissions, journals, cancellations and snapshots alongside measured throughput/allocation. Revert any timing/priority divergence or insufficient scale benefit.

### O19 — Reuse prepared study inputs above the memory budget

**Workflow and evidence — hypothesis.** [StudyReplayInputs][study-inputs], lines 20–27 and 68–103, bounds retained daily bars at 500,000 and records a null capture when unsuitable/over budget, causing per-run fallback reads. Existing within-budget reuse is already implemented.

**Proposal / smaller alternative.** Explore a study-owned temporary prepared dataset or external sorted replay with bounded memory. Smaller: measure fallback attempts, repeated bytes and duration around the threshold before adding storage.

**Expected effect / risks / cost.** Less repeated normalization/sorting/I/O for large sweeps at the cost of temporary disk and preparation. High effort, medium–high maintenance and medium–high evidence risk. Preserve sealed-partition checks, receipt order, corrections, independent run state, source scope, cleanup and disk-exhaustion behavior.

**Method / acceptance / rollback.** Run 0.45/0.55/2 million bars across 1/8/32 variants, including all preparation, read bytes, disk space, allocation and cancellation/restart cleanup. Require deterministic identical results/provenance and bounded resources. Revert if storage costs erase savings or source revision semantics weaken.

### O20 — Batch WPF financial row replacement and verify the viewport

**Workflow and evidence — hypothesis; Windows runtime unmeasured.** [AccountPortfolioViewModel][wpf-portfolio], lines 345–359, clears/adds positions individually. [Retained amount loading][wpf-amounts], lines 82–94, validates evidence then adds individual rows to an [ItemsControl][wpf-amount-control]. The [portfolio page][wpf-portfolio-page] wraps its shared grid in an outer scroll viewer; [grid recycling][wpf-grid] already exists.

**Proposal / smaller alternative.** Use the existing [BatchedObservableCollection][wpf-batched] pattern, prepare safe work off the dispatcher, and verify finite viewport/container realization. Smaller: change notification batching only. Avoid the active #4860 blotter paths.

**Expected effect / risks / cost.** Fewer dispatcher/layout invalidations and possibly fewer realized rows. Medium effort, low maintenance and medium presentation risk: preserve focus, selection, keyboard access, stale-request rejection, currencies, missing values and full evidence validation.

**Method / acceptance / rollback.** Trace actual Windows interactions with 1,000/10,000 rows: dispatcher blocking, container count, allocations and refresh-to-input-ready time. Compilation is not evidence of responsiveness. Require complete and correct presentation plus observed interaction benefit. Revert layout/notification changes that regress selection or accessibility.

### O21 — Reduce browser export copies and main-thread work

**Workflow and evidence — hypothesis.** [table-export.ts][web-export], lines 64–104, constructs shown-cell and CSV/XLSX matrices; [TableWorkbench][web-workbench], lines 370–382, prepares them on export interaction. Library loading is already lazy at lines 108–112, and server-paged tables already use server CSV export.

**Proposal / smaller alternative.** Format bounded CSV chunks from one captured selected-row context; assess a worker/server for large XLSX only after measuring transfer costs. Smaller: remove the redundant CSV matrix and yield between chunks.

**Expected effect / risks / cost.** Lower peak browser heap and shorter long tasks; workers can add copies. Medium effort and maintenance. Preserve exact financial strings, the text policy beyond 15 significant digits, formula protection, column/totals order, complete-population rules, scope changes and cancellation.

**Method / acceptance / rollback.** Use browser traces at 10,000/100,000 rows × 15 columns; compare exact CSV and exact-value XLSX cells, peak heap, longest task and total duration. Require context-bound complete exports and useful measured interaction/resource improvement. Reject a worker if transfer/extra memory erases it.

### O22 — Make portfolio-study CPU work cancellable and bounded

**Workflow and evidence — hypothesis.** [StrategyRunPortfolioStudyService][portfolio-study], lines 140–152, invokes synchronous study work without passing cancellation after its reads. Lines 430–460 build per-date overlap lists; 596–621 and 659–670 build holdings dictionaries per snapshot. Repeated leave-one-out drawn-cash sums at 251–257 are constrained by the eight-run cap.

**Proposal / smaller alternative.** Carry cancellation through CPU loops and reuse bounded per-study transient accumulators; precompute totals only with decimal-order equivalence established. Smaller: cancellation and allocation measurement alone.

**Expected effect / risks / cost.** Lower cancellation delay and transient allocation on long histories; the small leave-one-out arithmetic alone is low priority. Medium effort, low–medium maintenance and medium financial risk from carried dates, currency mismatch, offsetting holdings, missing snapshots and tail exclusions.

**Method / acceptance / rollback.** Exercise eight runs × 5,000 dates × 1,000 positions with controlled repeated holdings and coordinated cancellation. Require identical complete results, no published partial output and measured allocation/cancellation benefits. Revert altered arithmetic, contamination between studies or more retained memory than the removed transients justify.

### O23 — Batch or bound distinct-security report enrichment

**Workflow and evidence — hypothesis.** [ReportGenerationService][report-generation], lines 88–105, already deduplicates securities, then awaits each distinct Security Master reference sequentially. Actual backing-store I/O cost has not been established here.

**Proposal / smaller alternative.** Prefer an existing typed bulk/as-of read; otherwise evaluate bounded concurrency with deterministic assembly and the same captured as-of. Smaller: record actual query count and duration, retaining sequential reads if cheap. Coordinate #4894 before changing this seam.

**Expected effect / risks / cost.** Lower latency only when reference I/O is material. Small–medium effort, low–medium maintenance and medium consistency risk: preserve reference versions, missing-reference quality, totals and bounded connection pressure.

**Method / acceptance / rollback.** Use a local synthetic backing store with 100/1,000/10,000 unique securities; compare sequential, typed bulk and bounded concurrent reads using actual query evidence. Require identical versions/totals, no query amplification and useful end-to-end report savings. Revert snapshot drift, connection contention or negligible benefit.

## Reuse and remaining evidence

The selected curve experiment extends the representative scale of existing financial benchmark coverage rather than replacing it. The baseline [FinancialModelBenchmarks][financial-benchmarks] has a two-pillar/two-payment curve case; the actual repeated-payment consumer needs larger fixtures and exact financial equivalence evidence. Existing ledger/replay/retained-study benchmarks should similarly be reused when investigating their domains. A benchmark result for one component does not substitute for full application, database, Windows desktop or browser measurements.

Deferred opportunities require their stated fixtures and contracts before implementation. In particular, this portfolio supplies no PostgreSQL execution plans, production disk-throughput claims, Windows responsiveness results, browser long-task timings or aggregate mixed-workload capacity. The companion report records the measured batch and exact executed/unexecuted validation; it should be read with this portfolio when deciding subsequent work.

[curve-results]: ../../benchmarks/results/curve-valuation-2026-12-25/comparison.json
[curves]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Contracts/SecurityMaster/SecurityCurves.cs#L293-L353
[fixed-income]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.FSharp.Pricing/FixedIncome.fs#L64-L94
[margin-store]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Risk/Scenarios/MarginStressRunStore.cs#L22-L44
[margin-service]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Risk/Scenarios/MarginStressScenarioService.cs#L85-L114
[write-once]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Storage/Store/WriteOnceJsonStore.cs#L104-L171
[catalog-search]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Storage/Services/StorageCatalogService.cs#L541-L606
[catalog-copy]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Storage/Services/StorageCatalogService.Persistence.cs#L257
[catalog-entry]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Contracts/Catalog/DirectoryIndex.cs#L135-L274
[duckdb]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Storage/Query/DuckDbQueryService.cs
[storage-registration]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Application/Composition/Features/StorageFeatureRegistration.cs#L234-L237
[workstation-endpoints]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.cs#L487-L516
[portfolio-study]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Backtesting/RunStudies/StrategyRunPortfolioStudyService.cs
[strategy-read]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Strategies/Services/StrategyRunReadService.cs
[strategy-repository]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Strategies/Interfaces/IStrategyRepository.cs#L223-L232
[strategy-store]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Strategies/Storage/StrategyRunStore.cs#L279-L307
[query-export]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.QueryExecutions.cs#L75-L151
[report-grid]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Reporting/ReportWriterGridEngine.cs
[maintenance]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Storage/Services/MaintenanceScheduler.cs#L101-L119
[archive-maintenance]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Storage/Maintenance/ScheduledArchiveMaintenanceService.cs
[retained-query]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Storage/Query/RetainedDataQueryStore.cs#L121-L139
[ib-results]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Storage/Store/JsonFileIBDataResultStore.cs#L44-L104
[ib-materializer]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Infrastructure/Adapters/InteractiveBrokers/IBDataResultMaterializer.cs
[archive-files]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Storage/Replay/JsonlArchiveFiles.cs#L32-L51
[market-store]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Storage/Store/JsonlMarketDataStore.cs#L88-L207
[artifact-catalog]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Storage/Reporting/PostgresReportingArtifactCatalog.cs#L18-L78
[backfill-log]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Application/Scheduling/BackfillExecutionLog.cs
[gap-remediation]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Application/Backfill/AutoGapRemediationService.cs
[dedup]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Application/Pipeline/PersistentDedupLedger.cs
[startup]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Application/Composition/Startup/StartupOrchestrator.cs#L79-L102
[workstation-start]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Application/Composition/Startup/ModeRunners/WorkstationModeRunner.cs#L35-L60
[pending-orders]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Backtesting/Engine/BacktestEngine.cs
[participation]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Backtesting/Engine/ParticipationBudget.cs#L40-L50
[study-inputs]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Backtesting/Engine/StudyReplayInputs.cs#L20-L103
[wpf-portfolio]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Wpf/ViewModels/AccountPortfolioViewModel.cs#L345-L359
[wpf-amounts]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Wpf/Features/Reporting/ReportRetainedAmountsViewModel.cs#L82-L94
[wpf-amount-control]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Wpf/Features/Reporting/ReportRetainedAmountsControl.xaml#L14-L29
[wpf-portfolio-page]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Wpf/Views/AccountPortfolioPage.xaml#L137-L190
[wpf-grid]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Wpf/Workstation/Controls/DenseDataGridControl.xaml#L52-L64
[wpf-batched]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Wpf/Workstation/ViewModels/Base/BatchedObservableCollection.cs
[web-export]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Ui/dashboard/src/lib/table-export.ts#L64-L112
[web-workbench]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Ui/dashboard/src/components/meridian/table-workbench.tsx#L370-L382
[web-table]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Ui/dashboard/src/components/meridian/ui-kit-primitives.tsx#L281-L295
[report-generation]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Reporting/ReportGenerationService.cs#L88-L105
[database-startup]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Application/Composition/DatabaseStartupPlan.cs#L38-L119
[backtest-readme]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Backtesting/README.md#L125-L132
[backtest-metrics]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Backtesting/Metrics/BacktestMetricsEngine.cs#L137-L165
[ledger-snapshot]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Storage/Ledger/PostgresLedgerJournalStore.ReportingSnapshot.cs#L20-L72
[backfill-workers]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Application/Backfill/HistoricalBackfillService.cs#L270-L301
[replayer]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Storage/Replay/JsonlReplayer.cs#L25-L50
[pipeline-policy]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/src/Meridian.Core/Pipeline/EventPipelinePolicy.cs#L55-L59
[financial-benchmarks]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/benchmarks/Meridian.Benchmarks/FinancialModelBenchmarks.cs#L16-L37
[ledger-benchmarks]: https://github.com/rodoHasArrived/Meridian-main/blob/7760d0cbee597a4528cc563332a8017d71e6487e/benchmarks/Meridian.Benchmarks/LedgerReportAmountBenchmarks.cs#L10-L48
