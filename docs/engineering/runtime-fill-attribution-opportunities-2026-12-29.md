# Meridian runtime performance and financial workload assessment

Review date: **2026-12-29, America/Phoenix**.
Reviewed origin/main: **a04e8af485b9bf5ba516ffc4788efbaed6b43eb0**.

**Assessment status:** comprehensive source review completed; opportunity 01 implemented and measured. The preregistered six-scenario experiment passed its financial-equivalence, latency and allocation criteria. Opportunities 02–22 remain source-supported, unmeasured proposals. Full-project and hosted validation limits are stated in the linked implementation report.


## Integration update after the measurement baseline

Before publication, main advanced to **`9b13a1c6d7d45b96d8508b7ada872642e0d01472`** (2026-12-29 18:37:48 America/Phoenix), including [#5071](https://github.com/rodoHasArrived/Meridian-main/pull/5071) and [#5046](https://github.com/rodoHasArrived/Meridian-main/pull/5046). This branch was rebased onto that exact commit. The comparison source, strategy models, promotion consumer, parity consumer and Backtesting.Sdk paths are unchanged between the original measurement baseline and the refreshed integration base. The candidate comparison source remains exactly the measured source SHA-256.

#5071 delivered a separate reconciliation-security preparation optimization. Its source and results were preserved, along with both benchmark dispatchers and both README sections. Its [21-opportunity reconnaissance](runtime-performance-opportunities-2026-12-29.md) remains a separate existing report; this batch's [22-opportunity assessment](runtime-fill-attribution-opportunities-2026-12-29.md) has a distinct filename. The shared notice-selection, profile-filter, factor-drift and deferred-browser hypotheses remain unmeasured follow-ups. #5046's open-break batching is now delivered, superseding its earlier open-PR status in the dated snapshot below.

The primary and sampler-control measurements remain labeled with **a04e8af**; they are not relabeled as a new full benchmark at **9b13a1c**. Post-integration verification passed: the affected Strategies project rebuilt with analyzers enabled (6 existing warnings, 0 errors), the probe and harness built with 0 warnings/errors, the same 27 financial cases passed, and the wide correctness smoke matched the original complete result. These receipts are recorded separately in [integration provenance](../../benchmarks/results/fill-attribution-2026-12-29/integration-provenance.json). The reconciliation measurements are stage-specific prior evidence and are not additive to this fill-attribution gain.

## Finding and selection

The strongest contained candidate is the comparison of retained backtest fills with observed paper/live fills. The reviewed baseline comparison repeatedly filters the full order population for each symbol and side, then repeatedly scans matched and unmatched populations for each symbol summary. It has two confirmed consumers: parity review and promotion disclosures. Request-local grouping can remove this repeated work without changing stored evidence, authorization, service lifetime, or the pairing algorithm. Its financial output can be compared exactly against the baseline and against independent hand-calculated examples. See [the comparison][fill-attribution], [parity consumer][parity], and [promotion disclosures][promotion].

This is one substantial workload-specific batch, with two complementary changes: ordered input grouping and one-pass symbol summaries. Their effects must be measured together; the individual gains must not be added as if independent. The smaller fallback is input grouping alone. The preregistered [implementation contract](runtime-fill-attribution-2026-12-29.md) specifies the experiment, financial invariants, allocation budget, regression scenarios, and rollback conditions.

The next strongest independent opportunities concern selecting only held Security Master projections for account notices, avoiding unused historical-download capture, and bounding display-only history reads. Broader concurrency, persistence, and UI proposals require more evidence and a wider correctness contract. They are retained as an investigation portfolio, not appended to this implementation batch.

## Evidence, scope, and limitations

The independent passes inspected production implementations and their consumers, existing tests and benchmarks, and recent or active performance work. Source links below are pinned to the reviewed commit. A confirmed repeated scan, copy, or query pattern is **implementation evidence**; it is not a measured latency, allocation, or CPU result.

Opportunity 01 has now been measured through the actual production calculation; opportunities 02–22 remain unmeasured. References to prior PR experiments describe their authors' evidence, not reruns at this commit. The independent A–U source-review passes did not execute those broader workloads. The selected implementation subsequently compiled and ran the scoped financial tests and paired experiment described below. No database mutation, provider call, live-account operation or production workload was executed. Document ingestion is excluded.

The application pass first inspected a provisional checkout, checked its diff to the final baseline, and rechecked startup after the baseline advanced. The initial PR snapshot reported #5022 as open; it merged before the final reviewed baseline and is correctly treated here as delivered. A refreshed connected-GitHub snapshot at **2026-12-29 17:32:34 America/Phoenix** returned 29 open PRs and complete changed-file lists for all 29. The overlap section distinguishes those open entries from work already delivered at the pinned baseline. Status can still change before publication.

This review distinguishes several forms of evidence:

- Source structure can establish that unnecessary work exists and identify its correctness boundary.
- A deterministic query-count, output, or allocation assertion can protect a specific implementation property.
- A controlled synthetic experiment can establish an effect for its documented population and environment.
- Actual Windows or browser interaction is needed to establish desktop or web responsiveness. Successful compilation does not establish it.
- Prior closed-loop response distributions, warm caches, and cold-store reads are different experiments. They cannot be combined into a universal production improvement.

The earlier source-review environment did not provide PowerShell: the availability check for pwsh returned exit 1. The resource-review heuristic was therefore not executed; the reported findings came from direct source inspection. This limitation does not imply that a heuristic would establish runtime performance.

## Independent A–U investigative passes

| Pass | Confirmed implementation and reviewed boundary | Finding and disposition |
| --- | --- | --- |
| A — application startup | [Host startup][host] has aggregate timing; endpoint construction already overlaps readiness. The [database plan][startup-plan] runs dependency-ordered initialization. | Preserve essential readiness. Opportunity 18 adds stage attribution before any further deferral or parallelism. No new cold-start result is claimed. |
| B — dependency and initialization efficiency | [Provider warmup][provider-warmup] asynchronously prepares credentials before synchronous factories and resolves registered capability objects. The inspected command provider has explicit ownership and disposal. | No confirmed redundant-container leak. Measure optional construction before changing lifetimes or moving failures to first use; covered by opportunity 18. |
| C — database performance | [Projection batching][projection-batches] already supports scoped reads and repeatable-read hydration. [Notice selection][notices], [query service][security-query], and [factor drift][security-endpoints] retain broader selection patterns. | Opportunities 02–06 require actual PostgreSQL plans, returned-row counts, query activities, and sparse/dense fixtures. No index is proposed without read/write and maintenance evidence. |
| D — storage architecture | [Run observation storage][run-observations] is partitioned by run but still reads the run population under a directory lock for append deduplication. [Historical processing][backfill] retains additional collections around durable receipts. | Opportunities 09, 12, and 13 address amplification. JSONL recovery and Parquet compaction overlap active work and are excluded from the selected batch. |
| E — historical-data processing | [HistoricalBackfillService][backfill] uses a fixed worker population, rate-limit feedback, and a serialized receipt/flush admission boundary. | Opportunities 12 and 13 remove only demonstrably unused capture or duplicate collection work. Provider price basis, completeness, identity, and receipt boundaries remain mandatory. |
| F — streaming and event pipelines | [EventPipeline][pipeline] distinguishes admission from durability, reuses per-consumer buffers, samples latency, and bounds recovery chunks. | No new measured streaming hot-path regression was established. Opportunities 16 and 17 reduce diagnostic/polling overhead; they must not affect event delivery or retained drop evidence. |
| G — memory management | [Remediation metadata][remediation], [daily capture][backfill], and [drop-statistics snapshots][drop-audit] have source-supported population growth or copying. | Opportunities 12–14 and 17 require live-memory and allocation measurements. No object pooling or shared mutable financial state is proposed. |
| H — quantitative research and backtesting | [Fill attribution][fill-attribution] is used by real parity and promotion consumers; [research execution][research] has per-request parallelism. Rolling-statistics optimization is already delivered in #4960. | Opportunity 01 is implemented and measured in the linked experiment. Opportunities 08 and 19 address repeated retained-input reads and concurrent studies, with isolation and determinism requirements. |
| I — financial calculations | [Fill attribution][fill-attribution], [NAV attribution][nav], and [external-GL review][external-gl] perform decimal calculations with meaningful ordering and rounding. | Opportunities 01, 07, and 10 remove repeated selection/reference work. Decimal arithmetic, accumulation order, rounding boundaries, and missing-versus-zero distinctions remain unchanged. |
| J — portfolio and ledger workloads | Journal selection is already improved by #5022. [Close roll-forward][close-services] contains repeated bucket scans, but this pass found no production caller for that method. | Opportunity 11 is conditional on establishing an actual consumer. Delivered open-break batching #5046 and accepted audit policy #4813 are not reimplemented. |
| K — reporting performance | [Report generation][report-generation] freezes its journal boundary and deduplicates identities; [historical lookup][reporting-lookup] retains point-in-time resolution. | Opportunity 06 batches compatible distinct historical references without discarding the evidence boundary; opportunity 07 shares current classifications only within one NAV request. |
| L — caching and invalidation | The inspected Security Master startup/listener resynchronization closes a missed-notification interval. [Browser loading][workspace-data] has scope and request-ownership protections. | Do not remove the second resynchronization solely because it resembles duplicate warming. Prefer request-local immutable reuse; preserve current owner checks, correction visibility, and null/error semantics. |
| M — asynchronous operations and cancellation | [Remediation disposal][remediation] synchronously waits for pending work. [Optional alert polling][price-alerts] and [drop polling][drop-polling] can overlap slow reads; historical workers already propagate cancellation. | Opportunities 15 and 16 address specific lifecycle/request behavior. The synchronous fill-comparison API has no cancellation token and the selected change makes no cancellation claim. |
| N — WPF responsiveness | [Posted ledger projection][wpf-ledger] and [journal projection][wpf-proof] clear and add rows individually. | Opportunity 22 is a Windows measurement/maintenance follow-up. Per-row notifications are a hypothesis, not an observed stall. Current repository direction pauses new WPF surfaces. |
| O — web application responsiveness | [Application routes][browser-app] are already lazy; [workspace loading][workspace-data] prioritizes the active workspace, then starts the remaining initial population. Main polling already drops overlap and respects visibility. | Opportunities 16, 20, and 21 narrow optional polling, deferred reads, and heavy shell code only after browser evidence. Existing scope/refusal/partial-state behavior must remain. |
| P — background coordination | [OperationalScheduler][scheduler] makes calendar/policy decisions without a shared resource lease. [Research][research] and [scan execution][scan] bound each request independently. | Opportunity 19 tests a host-owned analytical admission limit under equal offered load. It needs an explicit priority policy and must not disadvantage financially consequential work. |
| Q — scalability and resource limits | Historical workers and pipeline recovery are bounded. Unique remediation windows, full symbol maps, and large retained histories can still grow independently. | Opportunities 04, 09, 14, 17, and 19 target practical bounds. No distributed infrastructure is proposed for hypothetical scale. |
| R — operational observability | [Pipeline][pipeline], [host startup][host], and [existing workflow evidence][workflow-evidence] already provide substantial diagnostics; trade metrics have cardinality guards. | Opportunity 18 adds fixed startup stage labels. Do not infer unbounded cardinality from raw metric declarations, expose account data, or build another general monitoring layer. |
| S — architectural subtraction | [Fill attribution][fill-attribution], [account notices][notices], [run comparison][run-comparison], and [historical capture][backfill] repeat selection, hydration, or retention. | Opportunities 01, 02, 08, and 12 remove work at its source. A cache or background process is unnecessary for these candidates and would create additional lifetime costs. |
| T — preventive regression protection | Existing startup, historical durability/coverage, pipeline tracing, polling, lifecycle, and financial test suites provide suitable homes. The selected comparison can have deterministic independent financial fixtures. | Prefer full-output, query-count, bounded-population, and concurrency assertions. Experiment timing thresholds belong in opt-in benchmark acceptance, not ordinary wall-clock CI tests. |
| U — additional integrated opportunities | [Report generation][report-generation] and [NAV attribution][nav] repeatedly resolve compatible immutable references within one output; [run comparison][run-comparison] rereads retained inputs. | Opportunities 06–08 reuse only evidence with matching identity, scope, and revision semantics. They do not share mutable authoritative financial state or cross account boundaries. |

## Existing mechanisms and overlap

The baseline already includes meaningful performance controls. Historical workers number the smaller of configured concurrency and symbol population. Pipeline scratch buffers are reused; latency recording is sampled. Its sequence of validation, reservation, WAL durability, sink durability, deduplication durability, and WAL commitment is a recovery contract. Endpoint warmup is bounded and skips a single-processor host. Main browser reads cancel or supersede stale ownership, distinguish refusal from failure, and avoid overlapping main polling. These mechanisms must not be proposed again as new optimizations. See [historical processing][backfill], [pipeline][pipeline], [host][host], and [workspace loading][workspace-data].

### Open at the refreshed inspection

All entries in the following table were present in the refreshed 29-open-PR snapshot. File-list overlap checking was complete for that snapshot; only the direct #4800 comparison patch was fetched for line-level reconciliation. This is not a claim that every patch in every open PR was reviewed.

| Work | Relationship and treatment |
| --- | --- |
| [#4800](https://github.com/rodoHasArrived/Meridian-main/pull/4800) — strategy governance | Direct file overlap with the selected comparison, confirmed at head 3c34c1dd2b2499bdfe53a10e86e18c39616b2b01. Its inspected change generalizes the private Pair helper with a timestamp selector while preserving the algorithm. This batch leaves Pair itself unchanged and groups arrays at its caller. Integration must reconcile the selector argument and rerun combined financial regression validation; shared-file overlap is not claimed to be absent. |
| [#5040](https://github.com/rodoHasArrived/Meridian-main/pull/5040) — retained stress and offered-load experiments | Owns the fixed offered-arrival harness, retained-stress pooled reader, scoped multi-asset detail batching, and audit diagnostics. Its benchmark changes are adjacent, with no exact filename collision in the new fill-attribution workload, benchmark class, or program entrypoint. Reuse its workload machinery after reconciliation; do not duplicate it or add its warm/cold-path gains together. Transaction-local audit reuse was proposed, not demonstrated as delivered. |
| [#5046](https://github.com/rodoHasArrived/Meridian-main/pull/5046) — open reconciliation breaks | Batches joined account/run data instead of reading run histories account by account. Excluded from this batch. Reported client activity counts are not exact wire-protocol counts. |
| [#5051](https://github.com/rodoHasArrived/Meridian-main/pull/5051) — browser formatters | Adds a bounded currency-formatter cache. Excluded from this batch. Its isolated Windows/browser measurements do not prove full application paint, and churn costs need separate interpretation. |
| [#5047](https://github.com/rodoHasArrived/Meridian-main/pull/5047) — uncertain JSONL flush recovery | Correctness and restart-recovery work around terminal uncertain writes. Do not combine a speculative sink optimization with this change or remove its evidence checks. |
| [#5013](https://github.com/rodoHasArrived/Meridian-main/pull/5013) — Parquet recovery/compaction | Schema-safe recovery and immutable-part/catalog evidence. A part-count cap does not establish a byte or memory cap. No compaction implementation is proposed here. |
| [#5017](https://github.com/rodoHasArrived/Meridian-main/pull/5017) — historical evidence and contracts | Adjacent Security Master approval/history, retained input, migration, and contractual cashflow work. Opportunities 02 and 06 require reconciliation with its evidence semantics. |
| [#5050](https://github.com/rodoHasArrived/Meridian-main/pull/5050) — scoped fill receipts | Receipt/acknowledgment and race-reobservation work intentionally adds evidence reads. This assessment does not remove those reads or include document-ingestion portions. |
| [#5054](https://github.com/rodoHasArrived/Meridian-main/pull/5054) — external-GL certification | Adjacent grouping and certification behavior makes opportunity 10 a deferred or explicitly stacked change. |
| [#5057](https://github.com/rodoHasArrived/Meridian-main/pull/5057) — run comparison UI | Adjacent to opportunity 08, which also needs #4800 reconciliation. Preserve revision and authorization checks. |

The initial reviewed heads for the principal exclusions were #5040 at 17cacd0604ae8cf4bbb2b90a080257f11ed9c3c7, #5046 at f82ed97940debdf687e231b01a9be51d11b02eb1, and #5051 at 75e68c33f8d7b45289c68e52c4649ac89e5d07aa. These identify the inspected work rather than asserting that their branches remain unchanged.

The refresh also found eight newly open PRs, #5061–#5068, covering historical numeric evidence, WAL/Parquet evidence, and migration-drift checks. Their filename lists do not intersect the selected fill-attribution production and benchmark scopes. They remain relevant to any later historical/storage/startup implementation, so the absence of selected-scope overlap is not a general clearance for opportunities 12, 13, or 18. #5022's absence from the open list is consistent with its delivery at the reviewed baseline; no other disappearance is used to infer a merge.

### Delivered baseline work

| Work | Delivered behavior and interpretation |
| --- | --- |
| [#5022](https://github.com/rodoHasArrived/Meridian-main/pull/5022) | Journal header selection before full leg hydration, with same-line filtering, order, and overflow behavior. It is merged at this reviewed baseline; the earlier open status is stale. |
| [#5039](https://github.com/rodoHasArrived/Meridian-main/pull/5039) | Possible-claimant SQL, grouped scoped histories/readback, and one identifier insert statement per security. Managed-allocation gains do not imply that PostgreSQL normalization/sort cost disappears at larger or denser populations. |
| [#5024](https://github.com/rodoHasArrived/Meridian-main/pull/5024) | Bounded retained-stress summary/owner cache, reauthorization on requests, and fresh full reads on open/verify. Warm list reopening and first-read behavior are distinct. |
| [#4996](https://github.com/rodoHasArrived/Meridian-main/pull/4996) | Completion-boundary workflow receipts and contention experiments. Completion-driven workloads do not establish equal offered-load p95; #5040 addresses that measurement limitation. |
| [#4960](https://github.com/rodoHasArrived/Meridian-main/pull/4960) | Linear rolling mean/sample deviation and sampled latency. Small-window crossover costs remain relevant; do not reimplement the kernels. |
| [#5016](https://github.com/rodoHasArrived/Meridian-main/pull/5016) | Exact Ledger Explorer footer aggregation and validated same-text shortcut. Isolated component evidence does not establish full-host or WPF responsiveness. |
| [#5041](https://github.com/rodoHasArrived/Meridian-main/pull/5041) | Option-series contract-symbol index. #4991 is superseded, not an outstanding index opportunity. |
| [#5044](https://github.com/rodoHasArrived/Meridian-main/pull/5044) | Journal/period writer and atomic-lot read extraction. Structural refactoring is not itself a measured speedup. |
| [#4813](https://github.com/rodoHasArrived/Meridian-main/pull/4813) | Accepted newest-link posting verification with periodic/on-demand/pre-close full auditing and WholeLedger fallback. Its policy boundary must not be weakened under a performance label. |

Prior evidence is available in [startup results][startup-evidence], [workflow results][workflow-evidence], and [Security Master results][security-evidence]. Those different environments and request populations are context for investigation, not the baseline/candidate result of this review.

## Top seven priorities and selection rationale

The initial selection ranking used confirmed work amplification, real consumers, prospective user/resource impact, implementation size and financial risk. Opportunity 01 now has the measured outcome below. **The remaining ranking compares investigation priorities, not measured improvements.** Runtime benefit for opportunities 02–22 still requires workload-specific evidence.

| Rank | Opportunity | Prospective impact and scalability | Confidence, effort, and risk | Disposition |
| --- | --- | --- | --- | --- |
| 1 | 01 — retained-fill attribution | Wide-symbol parity/promotion review avoids repeated full-population filtering. | High source confidence; small-to-medium effort; contained ordering/decimal risk. | Implemented; complete financial equality and preregistered latency/allocation gates passed. |
| 2 | 02 — account contractual notices | Sparse account holdings no longer require hydration of the whole active universe. | High source confidence; small implementation, medium database proof; scope/order risk. | Unmeasured next candidate. |
| 3 | 12 — unused daily capture | Lower retained memory for resumed or no-checkpoint daily acquisitions. | High source confidence; small effort; narrow completeness/provenance risk. | Unmeasured; measure representative histories before retaining a change. |
| 4 | 04 — bounded display history | Newest-N history reads scale with visible rows rather than lifetime events. | High source confidence; medium effort; must separate display from reconstruction. | Unmeasured; requires actual store fixture. |
| 5 | 03 — factor-drift selection | Reduce universe hydration and potentially per-security history round trips. | High source confidence; medium-to-high effort; broad historical/truncation semantics. | Unmeasured larger follow-up. |
| 6 | 19 — shared research admission | Bound competing studies and protect foreground tails/peak memory on ordinary hosts. | Confirmed per-request multiplication; net benefit uncertain; medium effort and higher policy risk. | Unmeasured; use equal offered work and explicit workload policy. |
| 7 | 17 — compact drop-statistics reads | Remove full symbol-map allocation and payloads from narrow diagnostic requests. | High source confidence; small-to-medium effort; low-to-medium snapshot semantics risk. | Unmeasured, contained API/resource follow-up. |

Opportunities 06, 08–10, and 21 have more revision, recovery, active-work, or lifecycle obligations. Opportunity 11 has no confirmed production caller. Opportunity 18 is a preventive diagnostic capability and can be justified without claiming a speedup, but is not part of the selected comparison batch.

## Opportunity portfolio

### 01 — Group retained-fill attribution once

**Workflow and evidence — implemented and measured.** Parity and promotion disclosures compare backtest orders with observed orders. [StrategyRunFillAttribution][fill-attribution], around lines 91–131, scans expected and actual orders for each symbol/side key and repeats pair/unmatched scans for each symbol summary. [Parity][parity] and [promotion][promotion] are actual consumers.

**Optimization and smaller alternative.** The retained implementation uses invocation-local dictionaries of exact-size ordered arrays and one summary accumulator per symbol. It preserves the existing Pair algorithm and global sums. The smaller alternative groups only pairing inputs. At 1,000 symbols, the complete paired experiment measured 98.11% lower mixed-case median duration and 98.20% lower identical-case median duration; measured-thread allocation stayed within the preregistered budget. These are controlled synthetic-workload results. Existing order and delay sorting remain. The higher-allocation `ToLookup` prototype was rejected; see the [implementation and measurement report](runtime-fill-attribution-2026-12-29.md).

**Risk, effort, maintenance.** Low-to-moderate financial risk concentrated in ordering, decimal accumulation, null summaries, and ranked ties. Small-to-medium effort and low ongoing maintenance; no cache invalidation, storage, or service-lifetime mechanism. Reconcile #4800.

**Measurement, acceptance, rollback.** Time the actual Compare method on 1/10/100/1,000 symbols with deterministic partial/missing/extra fills, measuring allocation, CPU, GC, and variability. Require complete output/text equality and independent financial results. The preregistered wide-case gate is at least 25% median improvement with no more than 5% allocation increase; investigate one-symbol increases above 0.5 ms. Narrow or revert on failed equivalence, isolation, budget, or meaningful benefit.

### 02 — Retrieve only held securities for account notices

**Workflow and evidence — unmeasured.** [SecurityContractNoticeService][notices], lines 61–89, obtains held IDs, loads every active security, then discards unheld projections. [The endpoint][notice-endpoints] checks account access first. [Projection batching][projection-batches] already supports a scoped reader.

**Optimization and smaller alternative.** For account-scoped requests, use the existing batch-reader capability, retain Active filtering and policy/schedule evaluation, and preserve a compatibility fallback. The smallest alternative returns early for a known empty holdings set, retaining unknown-versus-empty semantics. Expected benefit is hydration/allocation proportional to holdings in sparse accounts, with no persistent cache.

**Risk, effort, maintenance.** Small implementation, medium database proof, low maintenance. Preserve account scope, missing IDs, normal ordering, and status filters. The batch reader's requested-ID/local-mutation order differs from the old universe display-name order; do not accidentally change tied notices. Do not invent historical semantics absent from this API.

**Measurement, acceptance, rollback.** PostgreSQL fixtures with 1,000/20,000 securities and 0/25/500/all held; measure plans, client query activities, rows, bytes, allocation, and duration. Require identical notices, gaps, dates, source fields, zero/unlinked holdings behavior, policy refusals, and cancellation. Restore the original selection path on any discrepancy or insignificant sparse-case benefit; no DDL rollback is needed.

### 03 — Bound factor-drift selection before hydration

**Workflow and evidence — unmeasured.** [SecurityMasterEndpoints][security-endpoints], lines 877–891, clamps take to 1–5,000 but first loads all securities, filters/sorts in memory, then invokes the history builder per selected candidate. Scanned and truncated fields are observable output.

**Optimization and smaller alternative.** Select the canonical class and deterministic IDs in a bounded database query with a truthful overflow/count contract, then batch compatible history/observations. The smaller first step changes only initial selection. Expected benefit is lower full-universe materialization; history batching may separately reduce round trips.

**Risk, effort, maintenance.** Medium-to-high effort and moderate contract maintenance. Preserve selected IDs, effective/recorded cutoffs, history completeness, unsupported observations, and honest truncation. Add indexes only if representative plans justify write and maintenance costs.

**Measurement, acceptance, rollback.** PostgreSQL fixtures of 20,000–100,000 securities, 100/1,000/5,000 structured-credit candidates, and long histories; inspect plans, query activities, rows, allocation, and latency. Require exact drift findings, selected order, scanned/truncated fields, missing data, and cancellation. Restore the original selection route if any historical or truncation semantics differ; never remove retained evidence to meet a limit.

### 04 — Bound display-only Security Master history

**Workflow and evidence — unmeasured.** [SecurityMasterQueryService][security-query], lines 188–195, loads a full event stream, sorts descending, then takes the newest requested rows. A small visible page pays lifetime-history cost.

**Optimization and smaller alternative.** Add an explicitly bounded newest-events read for this display contract, keeping complete stream APIs for reconstruction and validation. Smaller alternative: avoid sorting only where the store's ordering guarantee is explicit, while still accepting full transfer cost. Expected effect is returned rows and allocation following the requested page.

**Risk, effort, maintenance.** Medium effort and low-to-medium maintenance. A partial display must never masquerade as complete provenance or be reused for rebuilding. Preserve event identity, ordering, malformed-entry behavior, cancellation, and authorized scope.

**Measurement, acceptance, rollback.** One security with 100/10,000/100,000 events and requested sizes 25/100; measure rows, queries, bytes, allocations, and latency. Require exact newest identities/order, applicable limits, and unchanged full reconstruction behavior. Return the caller to the full reader if semantics differ or a representative store shows no benefit; no historical rows are deleted.

### 05 — Prefilter profile searches before materialization

**Workflow and evidence — unmeasured.** [SecurityMasterQueryService][security-query], lines 172–185, delegates ordinary searches to SQL but profile criteria load all projections and evaluate filters, sorting, and paging in memory.

**Optimization and smaller alternative.** Push conservative canonical class/status constraints into SQL while retaining exact profile predicate evaluation. Consider translated JSON predicates or indexes only with selectivity and write-cost evidence. A smaller bounded-scan alternative needs explicit continuation and partial-result semantics and cannot silently replace a complete search. Expected effect is less hydration for selective searches.

**Risk, effort, maintenance.** Medium implementation and recurring predicate-parity maintenance. Preserve null/empty profile meaning, case and locale behavior, deterministic page order, and complete match sets. False prefilter exclusions are financially consequential missing information.

**Measurement, acceptance, rollback.** Use 20,000–100,000 heterogeneous records and selective/nonselective filters, inspecting actual plans and all page boundaries. Require identical matches/order under unchanged data and useful population reduction. Keep the exact in-memory predicate path and revert the prefilter if equivalence or selectivity fails.

### 06 — Batch historical references in certified reports

**Workflow and evidence — unmeasured.** [ReportGenerationService][report-generation], lines 86–105, already deduplicates security IDs/legacy tickers and freezes its journal boundary, but awaits one lookup per distinct reference. [SecurityMasterReportingLookup][reporting-lookup], lines 122–149, preserves historical and fallback resolution modes.

**Optimization and smaller alternative.** A request-scoped batch historical lookup could resolve compatible identities against one consistent snapshot while retaining individual evidence. Smaller alternative: bounded concurrency over the existing calls only if the store and consistency contract allow it. Expected effect is fewer round trips for large distinct holdings.

**Risk, effort, maintenance.** Medium-to-high effort and contract maintenance. Never substitute current economics for historical references, remove missing/ambiguous classifications, leak account data, or discard the frozen journal boundary. Reconcile #5017/#5040 historical/scoped-read work.

**Measurement, acceptance, rollback.** Reports with 1,000/5,000 distinct instruments, repeated legacy identities, fixed as-of dates, and concurrent revisions; measure query count, rows, latency, and allocation. Require identical snapshot rows, receipts, decimal totals, missing classifications, and cancellation. Restore one-per-identity reads if a consistent historical batch cannot be proven.

### 07 — Reuse classifications within one NAV attribution response

**Workflow and evidence — unmeasured.** [NavAttributionService][nav], lines 38–62 and 87–93, computes each dimension and calls the classification helper per account. Repeated holdings can be read repeatedly across dimensions. [FundOperationsWorkspaceReadService][fund-workspace] is a consumer.

**Optimization and smaller alternative.** Deduplicate immutable current-reference results within one response, using the exact security-ID/normalized-legacy-ticker rules. Smaller alternative: skip noninstrument references only if this actually avoids a call beyond the helper's existing behavior. Expected effect is fewer repeated reads, not faster decimal arithmetic.

**Risk, effort, maintenance.** Small-to-medium effort, low maintenance, moderate identity/failure-semantics risk. Preserve cancellation and missing references; do not turn current-reference behavior into a historical financial correction. Avoid caching failures across requests or sharing authoritative state. Workflow priority is lower than confirmed parity/notices.

**Measurement, acceptance, rollback.** One, ten, and one hundred dimensional slices with overlapping instruments; measure distinct lookup counts and actual latency. Require exact NAV contributions, assets-minus-liabilities behavior, unclassified values, and scope. Remove reuse if revision or failure observations change, or if the backing store already eliminates meaningful repeated cost.

### 08 — Avoid repeated retained-run reads in one diff

**Workflow and evidence — unmeasured.** [StrategyRunComparisonService][run-comparison], lines 106–124, loads two details then calls comparison for the same IDs; [StrategyRunReadService][run-read], around line 815, retrieves them again. Promotion metadata is also reread. The diff deliberately withholds metrics on revision mismatch.

**Optimization and smaller alternative.** Derive details and metrics from one authorized immutable pair with an explicit consistency contract. Smaller alternative: share only the promotion lookup across existing reads. Expected effect is less artifact hydration and metadata work, subject to existing repository caching.

**Risk, effort, maintenance.** Medium effort and maintenance. Removing a second read can remove race detection; preserve or explicitly replace that check with a valid snapshot contract. Account authorization, current promotion state, and completeness remain required. Reconcile #5057 and #4800.

**Measurement, acceptance, rollback.** Instrument repository read counts and bytes for large artifacts, including revisions changing between the old first and second reads. Require identical metrics/compatibility/completeness or a separately reviewed consistent-snapshot contract, with unauthorized runs unavailable. Restore the two-stage path if consistency or actual benefit cannot be established.

### 09 — Scale run-observation append and locking

**Workflow and evidence — unmeasured.** [JsonlStrategyRunObservationStore][run-observations], lines 39–50, locks the directory and deserializes a run's history to deduplicate one append. Legacy reads share the lock; files are already per run and ReadSnapshotAsync already avoids the writer lock.

**Optimization and smaller alternative.** After measurement, use per-run durable lock identity plus a verified observation-ID index or append authority. Smaller alternative: move compatible read-only consumers to the existing snapshot API while leaving writes untouched. Expected effect is lower append amplification and less contention between unrelated runs.

**Risk, effort, maintenance.** High effort and recovery maintenance. Preserve cross-process exclusion, no duplicate IDs, unreadable counts, atomic append, cancellation, and restart/index reconstruction. An index's steady-state saving must include rebuild and validation costs.

**Measurement, acceptance, rollback.** 1/8/32 runs with 1,000/10,000/100,000 observations, concurrent reads/appends, and interruption fixtures; measure lock waits, disk bytes, allocation, and tails. Require no lost/duplicate evidence or scope leakage and successful recovery. Restore directory locking/full verification while retaining every original JSONL record if safety or representative benefit fails.

### 10 — Group selected external-GL activity once

**Workflow and evidence — unmeasured, deferred for overlap.** [ExternalGlReviewService.Exports][external-gl], lines 38–45, filters selected activity for each external account, materializes an array, and computes independent debit/credit/net sums. Up to 5,000 selected journals are permitted.

**Optimization and smaller alternative.** One request-local lookup under the exact account identity rules, preserving encounter order and each independent decimal accumulation. Smaller alternative: remove per-account array materialization while retaining scans. Expected effect is lower account-count multiplication on a large chart.

**Risk, effort, maintenance.** Small code change, medium financial proof, low ongoing maintenance. Preserve case sensitivity, overflow/rounding behavior, missing/unmapped accounts, whole-journal scope, gross controls, and export certification. Active #5054 changes adjacent grouping/certification; defer or stack deliberately.

**Measurement, acceptance, rollback.** 5,000 journals across 100/1,000 accounts, including offsetting gross activity, an unmapped line, and a zero-net gross mismatch. Measure end-to-end export preparation and allocation; require identical accept/refuse decisions, opening/debit/credit/closing controls, and exported bytes. Revert grouping alone on any difference, preserving approval requirements and export-disabled posture.

### 11 — Group close roll-forward rows after confirming a consumer

**Workflow and evidence — unmeasured, user impact unverified.** [AccountingCloseServices][close-services], lines 513–563, forms account/dimension buckets and repeatedly scans opening/activity/FX rows, recomputing dimension signatures. Unit-test callers exist; this pass did not locate a production consumer.

**Optimization and smaller alternative.** Group under the exact existing equality contract and retain per-group decimal order, representative dimensions, and evidence order. Smaller alternative: precompute dimension signatures. Expected effect is fewer bucket-by-population comparisons and repeated strings only if this method is a consequential workload.

**Risk, effort, maintenance.** Medium effort, low recurring overhead, moderate equality risk. BuildBucketKey normalization and SameAccountAndDimensions comparison must not be assumed interchangeable. Missing dimensions, source IDs, and approval IDs are output contracts.

**Measurement, acceptance, rollback.** First establish an active consumer; then use 1,000/10,000 buckets with varied dimension maps and revisions. Require independently established closing equals opening plus activity plus FX, exact evidence/order, and all current edge cases. Do not implement without user impact; remove grouping if equalities differ or meaningful savings are absent.

### 12 — Skip daily capture that cannot be consumed

**Workflow and evidence — unmeasured.** [HistoricalBackfillService][backfill] creates fetchedDaily at lines 375–376 and enqueues daily events at 607–612. Its sole consumer, lines 436–442, requires a checkpoint store, daily full-download mode, and no partial acquisitions. Resumed/no-checkpoint runs retain duplicate references without consuming them.

**Optimization and smaller alternative.** Create/populate full-download capture only when eligible; preserve the final partial-acquisition withholding check. Smaller alternative: guard the enqueue alone. Expected effect is less retained memory/queue allocation in ineligible modes; provider and durable I/O may dominate elapsed time.

**Risk, effort, maintenance.** Small effort, low maintenance, low-to-medium completeness/provenance risk. Keep full-download adjustment evidence, normal batch receipts, price basis, source, session coverage, and publication order exact.

**Measurement, acceptance, rollback.** Fixed synthetic daily histories with checkpoint/no-checkpoint and resume/full modes at representative worker counts; measure allocation, live/peak heap, elapsed time, and exact receipts. Require no ineligible capture, identical eligible evidence, and unchanged incomplete-download behavior. Revert on any retained-evidence difference or immaterial savings at realistic populations.

### 13 — Reduce historical batch copies while preserving receipts

**Workflow and evidence — unmeasured.** [HistoricalBackfillService][backfill], lines 549–607, maps bars to event tuples; lines 617–631 group by provider and copy groups into arrays before coverage and hash processing.

**Optimization and smaller alternative.** Build provider groups once, keeping encounter order and one canonical immutable collection per receipt; reuse compatible session summaries within that batch. Smaller alternative: remove only one proven redundant materialization. Expected effect is fewer reference arrays and less transient heap for large intraday acquisitions.

**Risk, effort, maintenance.** Medium effort/risk and low-to-medium maintenance. Do not combine provider receipts, change hash input order, release the batch-commit gate before durability, omit observations, or alter source-specific identity, completeness, cancellation, and acquired-series evidence. Check provider-correctness overlap.

**Measurement, acceptance, rollback.** Several million synthetic intraday observations partitioned by provider; compare peak heap, allocation, durable throughput, and cancellation. Require exact hash inputs/order, provider separation, expected/observed sessions, partial coverage, and restart receipts. Revert if evidence changes or memory merely moves to a longer-lived collection.

### 14 — Expire safe remediation metadata

**Workflow and evidence — unmeasured.** [AutoGapRemediationService][remediation] retains terminal idempotency entries after lines 749–885 and never removes expired symbol/provider cooldown keys at 1000–1035. Distinct date windows can grow process state. There is no unbounded waiting-task queue here: lines 782–795 use immediate semaphore admission and reject excess work.

**Optimization and smaller alternative.** Prune safely expired terminal metadata with exact-entry removal and an explicit attempt-count policy, retaining in-flight state and durable history. Smaller alternative: expire cooldown keys only. Expected effect is bounded lifetime memory related to recent activity rather than all historic keys.

**Risk, effort, maintenance.** Medium effort, ongoing maintenance, and concurrency/retry risk. Racy eviction can create duplicate owners; terminal state may encode meaningful attempt history.

**Measurement, acceptance, rollback.** Deterministic clock, many unique windows, same-key races, and repeated completed-key access; measure retained counts and heap outside timed full-GC phases. Require no active eviction, duplicate execution, changed cooldown results, lost history, or altered transient/cancel retry behavior. Roll back pruning on any such outcome.

### 15 — Drain remediation asynchronously during shutdown

**Workflow and evidence — unmeasured.** [AutoGapRemediationService.Dispose][remediation], lines 384–390, synchronously waits on pending tasks for up to ten seconds. It already defers cleanup safely after timeout.

**Optimization and smaller alternative.** Add a host-owned async drain and await it before disposal, preserving atomic no-new-work registration, bounded deadline, fault observation, and exact-once cleanup. Smaller alternative: connect the existing drain to an established shutdown participant. Expected effect is freeing the caller thread; this does not accelerate noncooperative provider work.

**Risk, effort, maintenance.** Medium lifecycle effort/risk and low ongoing maintenance. Never dispose resources under active callbacks or create an unobserved detached task.

**Measurement, acceptance, rollback.** Controlled completion/cancellation barriers, measuring caller thread occupancy, drain latency, and cleanup outcomes without sleep-based tests. Require bounded shutdown, no late admission, observed faults, and correct deferred cleanup. Revert if resource ownership becomes ambiguous or safe shutdown regresses.

### 16 — Coalesce optional browser polling

**Workflow and evidence — unmeasured.** [Price-alert polling][price-alerts], lines 240–278, launches interval ticks without an in-flight guard. [Drop-count polling][drop-polling], lines 31–41, has the same pattern. Cleanup cancels; alerts already stop polling for a healthy push stream and on authorization refusal. Main workspace polling already drops overlap.

**Optimization and smaller alternative.** Allow one active read per hook/scope, coalescing later ticks. Hidden-document suspension is appropriate only where the established status/alert policy permits it. Smaller alternative: a per-effect pending guard. Expected benefit appears when responses exceed the interval; fast-server traffic may be unchanged.

**Risk, effort, maintenance.** Small effort, low maintenance, low-to-medium freshness risk. Do not indefinitely postpone alert evaluation, mark stale success fresh, or weaken refusal handling.

**Measurement, acceptance, rollback.** Fake intervals with delayed/reordered responses plus a throttled real-browser synthetic host; measure maximum concurrent reads, bytes, updates, and cancellation. Require at most one read per effect, correct scope disposal, truthful unavailable/refused states, and eventual refresh. Revert if established alert cadence or semantics are lost.

### 17 — Serve compact and direct drop statistics

**Workflow and evidence — unmeasured.** [DropCountsBySymbol][drop-audit], lines 71–73, copies the entire map. Both full-map and single-symbol [quality endpoints][quality-endpoints], around lines 307 and 334, use GetStatistics. The [shell hook][drop-polling] needs only total drops and affected-symbol count.

**Optimization and smaller alternative.** Offer a compact summary and direct single-symbol lookup, retaining the full diagnostic map for its consumers. Smaller alternative: fix the single-symbol endpoint without adding a route. Expected effect is allocation/payload proportional to requested information.

**Risk, effort, maintenance.** Small-to-medium effort, low maintenance, low-to-medium snapshot risk. Concurrent counters already form a moving snapshot; do not imply stronger atomicity. Keep permissions, unavailable/configured distinction, and all retained audit lines.

**Measurement, acceptance, rollback.** 100/10,000/100,000 affected symbols and concurrent updates under fixed request populations; measure allocation, payload, and median/tail latency. Require equal quiescent counts, unchanged permission behavior, no audit loss, and explicit concurrent semantics. Restore the old response path if semantics change or bounded populations show no meaningful saving.

### 18 — Attribute startup stages before changing sequencing

**Workflow and evidence — unmeasured preventive capability.** [UiServer.StartAsync][host], around lines 1445–1491, times aggregate startup. [DatabaseStartupPlan][startup-plan], lines 87–98, runs ordered modules without a common per-stage breakdown. [Provider warmup][provider-warmup], lines 94–124, resolves registered capabilities. Prior startup results belong to different environments.

**Optimization and smaller alternative.** Add fixed-label stage timing for database readiness, required ledger verification/recovery, hosted start, provider warmup, and readiness. Smaller alternative: collect stage events in the existing startup probe/logs. Expected result is diagnosability, not an asserted acceleration.

**Risk, effort, maintenance.** Small-to-medium effort, low risk/maintenance if labels are bounded. Never defer authorization, schema readiness, or required ledger integrity to make the startup number smaller.

**Measurement, acceptance, rollback.** Fresh processes with new/migrated synthetic databases at 1/2/4 CPU limits, idle and competing load; capture stage time, CPU, query activities, first health, first authenticated useful response, and variation. Require all readiness/failure/cancellation stages and negligible declared overhead. Remove instrumentation if it obscures startup or adds sensitive/high-cardinality data.

### 19 — Coordinate research admission across requests

**Workflow and evidence — unmeasured.** [OperationalScheduler][scheduler], lines 88–154, applies trading-calendar/resource flags without a shared lease. [Research service][research], lines 466–468 and 590–593, and [scan service][scan] create bounded parallel loops separately per request. Accepted concurrent requests can multiply those bounds.

**Optimization and smaller alternative.** A host-owned analytical-run limit with bounded cancellation-aware waiting, visible queue status, and an explicit financial-work priority policy. Start with a conservative fixed cap before adaptive heuristics. Smaller alternative: limit simultaneous Strategy Builder studies only. Expected effect is more predictable foreground tails and memory, possibly longer individual study completion.

**Risk, effort, maintenance.** Medium effort/maintenance and medium-to-high operational risk. Do not silently prioritize analytics over posting, reconciliation, durable ingestion, or shutdown.

**Measurement, acceptance, rollback.** Reuse #5040's offered-load machinery after reconciliation for 0/1/2/4 studies alongside durable ingestion and account reads. Measure waiting, completion, tails, memory, throughput, and cancellation with equal offered work. Require deterministic isolated studies, bounded queues, explicit admission outcomes, and preserved financial durability. Revert if useful throughput falls without a justified foreground benefit.

### 20 — Narrow deferred browser bootstrap reads

**Workflow and evidence — unmeasured.** [use-workstation-data][workspace-data], lines 570–594, loads the active workspace first and then starts initial remaining entries with Promise.allSettled. [Routes][browser-app] are already lazy. Background reads can still load workspaces the user has not visited.

**Optimization and smaller alternative.** Load only cross-workspace reads needed by visible shell state or pace the remaining batch, retaining explicit not-yet-loaded states. Smaller alternative: cap deferred-read concurrency without a new cache. Expected benefit is lower initial network/database/serialization interference; later navigation may wait longer.

**Risk, effort, maintenance.** Medium effort/maintenance and UI scope risk. Retain session revalidation, request ownership, authority/refusal handling, and truthful shell counts.

**Measurement, acceptance, rollback.** Actual browser network/interaction traces on a synthetic host with large position/history payloads, idle and under load; include route transitions and late-response races. Require no stale account/session display, no denied state overwritten by a late response, and meaningful first interaction benefit without unacceptable navigation cost. Revert if work is merely delayed with no user benefit.

### 21 — Split heavy optional shell bodies after attribution

**Workflow and evidence — unmeasured.** [app.tsx][browser-app] statically imports the command palette, investigations dialog, and notification center, while route modules and amount-passport drawer already use lazy imports. [Investigations dialog][investigations], lines 73–76, subscribes even when closed and owns pending-note persistence.

**Optimization and smaller alternative.** Use the production chunk graph to identify a materially heavy optional visual body, then load that body lazily while keeping required state/persistence ownership mounted. Smaller alternative: split a single measured body. Expected benefit is lower entry parse/evaluation cost with added first-open latency.

**Risk, effort, maintenance.** Medium effort, lifecycle risk, and maintenance. Naive unmounting can lose pending notes; preserve keyboard behavior, focus, loading/error state, and persistence.

**Measurement, acceptance, rollback.** Production bundle bytes and CPU-throttled browser parse/evaluate, first useful interaction, and first-open p95 on identical artifacts/hosts. Require exact state/focus/persistence behavior and meaningful initial benefit. Revert when added loading/lifecycle complexity exceeds measured value.

### 22 — Measure and batch WPF ledger notifications if warranted

**Workflow and evidence — unmeasured, conditional maintenance.** [PostedLedgerViewModel][wpf-ledger], lines 892–924, clears and adds trial-balance rows individually. [AmountProof projection][wpf-proof], lines 81–118, invalidates proof then clears and adds each journal leg.

**Optimization and smaller alternative.** If Windows traces establish notification cost, prepare immutable rows off the dispatcher where valid and use an established bulk-update seam. Smaller alternative: batch notifications alone. Expected effect is less dispatcher occupation for large ledgers; Linux compilation supplies no responsiveness evidence.

**Risk, effort, maintenance.** Medium effort/presentation risk and low-to-medium maintenance. Keep accounting-basis totals, row identity, selection, proof invalidation, and error states exact. Respect the repository's pause on new WPF surfaces.

**Measurement, acceptance, rollback.** Actual Windows WPF interaction at 1,000/10,000/50,000 legs, including input latency, allocation, selection, and proof races. Require observed responsiveness benefit and exact presentation/financial states. Revert batching on selection, proof, or error regression. If Windows is unavailable, report the evidence gap and do not claim completion.

## Selected workload: financial and measurement contract

The full [implementation contract](runtime-fill-attribution-2026-12-29.md) governs opportunity 01. The most important financial boundaries are:

1. Preserve the shared inclusive UTC-date range and missing retained-fill assessment.
2. Preserve empty OrderId fallback to FillId, trimmed uppercase symbol identity, and separate buy/sell grouping.
3. Preserve partial-fill quantity, decimal weighted-average price, commission sum, and earliest timestamp.
4. Preserve stable timestamp/quantity/price sorting, expected-first key encounter order, and the inclusive one-day greedy match.
5. Preserve global decimal accumulation and existing rounding boundaries. Do not rebuild global amounts from rounded symbol totals or replace money arithmetic with floating point.
6. Preserve signed delays and equal-absolute-delay tie behavior: the sorted negative delay wins an equal early/late tie.
7. Preserve no-pair nulls, zero results, every detail string, and top-ten ordering by unmatched count, absolute rounded effect, then ordinal symbol.
8. Keep state invocation-local and inputs immutable. Concurrent comparisons must remain isolated.
9. Preserve the parity consumer's scope/comparability and promotion disclosure/acknowledgment behavior. The calculation itself grants no authority.

The synthetic experiment uses 20 orders per buy/sell side at 1/10/100/1,000 symbols. Mixed cases include partial fills, quantity and price differences, fees, missing orders, and extra orders; identical-economics cases cover the small and wide extremes. Fixture generation, correctness assertions, result serialization, and hashing are outside the timed Compare call.

Both revisions must use identical Release settings, benchmark source, runtime configuration, inputs, and environment. The contract calls for fresh processes in alternating baseline/candidate order, five warmups and 31 measured comparisons per process, and three process pairs per scenario. Save individual samples and full outputs. Compare the complete serialized result and digest between binaries, rather than only checking repetition within one binary.

Record the actual CPU model and quota, operating system, memory limits, .NET runtime/GC configuration, binary/source identities, culture, cache/warmup state, repetitions, timing distribution, variability, allocation, CPU, GC, and sampled process/managed memory. Process CPU and GC include the sampler; a ten-millisecond sampler can miss short peaks. Warm in-process CPU/memory comparison results do not establish startup, database, storage, browser, WPF, network, or production latency.

Independent hand-calculated cases supplement baseline equality. For example, buying ten at 101 instead of 100 and selling ten at 108 instead of 110 yields 30 worse execution on 2,100 baseline notional, or 142.86 basis points. Boundary regressions must also include exact one-day/one-tick-over pairing, order-ID fallback, missing/no-pair outputs, midpoint rounding, nontrivial decimal accumulation, signed-delay ties, deterministic top-ten ties, and input immutability/concurrency. A copy of old code is a parity oracle, not an independent financial oracle.

## Validation boundaries and measured result

The source-only independent reviews did not execute builds, benchmarks, database tests, or Windows/browser runtime validation. Existing relevant test homes include startup plan/warmup, historical coverage/resume/durability/session tests, remediation lifecycle, pipeline trace propagation, dropped-event audit, browser workspace/drop/alert hooks, and PostedLedgerBasisArrivalTests. Their existence is not a passed result.

The selected wide mixed case measured **6,000.2926 → 113.6633 ms** and the wide identical case **5,968.3467 → 107.2586 ms**, using the median of three process medians. All **1,116 measured complete outputs** matched across revisions and passed independent fixture oracles. The unchanged baseline and candidate each passed the same **27 focused financial cases**; a final formatted candidate rerun also passed. See the [authoritative result, methodology and validation report](runtime-fill-attribution-2026-12-29.md) and [raw receipts](../../benchmarks/results/fill-attribution-2026-12-29/README.md). The report separates the primary experiment from a periodic-sampler sensitivity control and records failed normal build/analyzer attempts, unexecuted integration/runtime checks and remaining hosted gates. No production, whole-application, database, WPF or browser speedup is inferred from this comparison.

## Commit-pinned source references

[fill-attribution]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Strategies/Services/StrategyRunFillAttribution.cs
[parity]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Ui.Shared/Services/StrategyRunParityService.cs
[promotion]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Strategies/Services/PromotionService.Disclosures.cs
[notices]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Application/SecurityMaster/SecurityContractNoticeService.cs
[notice-endpoints]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Ui.Shared/Endpoints/SecurityMasterEndpoints.ContractNotices.cs
[projection-batches]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Storage/SecurityMaster/PostgresSecurityMasterStore.ProjectionBatches.cs
[security-query]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Application/SecurityMaster/SecurityMasterQueryService.cs
[security-endpoints]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Ui.Shared/Endpoints/SecurityMasterEndpoints.cs
[report-generation]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Reporting/ReportGenerationService.cs
[reporting-lookup]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Reporting/SecurityMasterReportingLookup.cs
[nav]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Reporting/NavAttributionService.cs
[fund-workspace]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Ui.Shared/Services/FundOperationsWorkspaceReadService.Ledger.cs
[run-comparison]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Ui.Shared/Services/StrategyRunComparisonService.cs
[run-read]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Strategies/Services/StrategyRunReadService.cs
[run-observations]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Strategies/Storage/JsonlStrategyRunObservationStore.cs
[external-gl]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.FinancialOperations/AccountingSystem/ExternalGlReviewService.Exports.cs
[close-services]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.FinancialOperations/AccountingClose/AccountingCloseServices.cs
[backfill]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Application/Backfill/HistoricalBackfillService.cs
[remediation]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Application/Backfill/AutoGapRemediationService.cs
[pipeline]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Application/Pipeline/EventPipeline.cs
[drop-audit]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Application/Pipeline/DroppedEventAuditTrail.cs
[quality-endpoints]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Ui.Shared/Endpoints/StorageQualityEndpoints.cs
[host]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian/UiServer.cs
[startup-plan]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Application/Composition/DatabaseStartupPlan.cs
[provider-warmup]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Infrastructure/Adapters/Core/ProviderServiceExtensions.cs
[scheduler]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Platform/Scheduling/OperationalScheduler.cs
[research]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Backtesting/StrategyBuilder/StrategyBuilderResearchService.cs
[scan]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Backtesting/StrategyBuilder/StrategyBuilderScanService.cs
[workspace-data]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Ui/dashboard/src/hooks/use-workstation-data.ts
[price-alerts]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Ui/dashboard/src/lib/price-alerts/service.ts
[drop-polling]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Ui/dashboard/src/lib/use-dropped-events.ts
[browser-app]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Ui/dashboard/src/app.tsx
[investigations]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Ui/dashboard/src/components/meridian/investigations-dialog.tsx
[wpf-ledger]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Wpf/ViewModels/PostedLedgerViewModel.cs
[wpf-proof]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Wpf/ViewModels/PostedLedgerViewModel.AmountProof.cs
[startup-evidence]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/benchmarks/results/host-startup-2026-12-24/README.md
[workflow-evidence]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/docs/engineering/workflow-performance.md
[security-evidence]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/benchmarks/results/conflict-queue-2026-12-29/README.md
