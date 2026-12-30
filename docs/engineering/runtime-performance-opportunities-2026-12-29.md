# Source investigation, opportunity portfolio and selection rationale

Review date: **December 29, 2026, America/Phoenix**. Source baseline for these sections: **`a04e8af485b9bf5ba516ffc4788efbaed6b43eb0`**. All source links below are pinned to that commit. These sections describe source inspection and the initial measurement shortlist. The implementation, current measurements, exact validation outcomes and draft PR receipt belong in the lead report's separate results sections.

## Evidence boundary and current product direction

**A source-confirmed repeated operation is a performance hypothesis until a representative workload measures its cost.** None of the 21 opportunities below receives a new speedup claim from source inspection. Historical measurements are separated explicitly. A measured result for the selected reconciliation batch does not establish performance for other services, other datasets, production hardware, database workloads or either UI.

The current repository guidance puts reconciled holdings, entity books/tax records, decision records and a first bounded live strategy in that order. The browser workstation leads operator UI delivery. WPF is paused for new surfaces and parity work, while build/test maintenance and breakage fixes continue. Fund management remains a deferred specialization. This makes efficient reconciliation and narrowly scoped Security Master reads stronger near-term choices than new fund features. Behavior-preserving maintenance of existing fund calculations remains distinct from expanding a paused product lane. [Current repository guidance][G01] [Verification tiers][G02]

Document ingestion is excluded. No opportunity proposes weakening financial validation, replacing decimal arithmetic with approximate floating-point calculations, retaining authoritative financial state in a cross-request cache, or changing live trading/account permissions.

## Existing mechanisms and overlapping work

The baseline already contains substantial optimization machinery. The next change should build on it.

- **Startup:** endpoint JSON-contract warm-up and batched migration-record reads already exist. The committed startup report records additional CPU and memory costs, so warm-up should not be treated as a free universal improvement. Configuration still has distinct minimal, logging and prepared reads. [Startup report][H01] [Bootstrapper][S12]
- **Streaming:** bounded channels, adaptive batches, consumer-local reusable buffers, conditional per-event logging, sampled latency and explicit durability phases already exist. Persistence-sensitive configurations retain ordering constraints. A throughput optimization must preserve validation, reservation, WAL flush, sink flush, dedup commit and recovery sequencing. [Event pipeline][S16]
- **Replay/storage:** bounded sort runs, merge fan-in, process admission, source-read gates, private spools, ordered-run shortcuts and bounded pages already exist. Replay validates persisted records before symbol filtering and verifies sealed inputs. [Replay][S08] [Spool implementation][S08b]
- **Browser reads:** active-workspace prioritization, request ownership, cancellation, refused-access handling, account/session scoping and visibility-aware polling already exist. Quote connections and unchanged snapshots are shared. These are constraints to preserve, not missing features to recreate. [Workstation reads][S13] [Polling][S13b] [Quote stream][S13c]
- **Large tables:** browser tables already provide optional windowing and a default 100-row DOM cap, with keyboard/focus tests. The maintained WPF blotter has a layout test over 1,010 rows that asserts fewer than 200 visual containers. These are structural checks, not measurements of an actual user's interaction latency. [Browser table][S15] [Browser tests][S15b] [WPF tests][S15c]
- **Financial calculations:** the curve interpolator's allocation-free bracket selection has already been measured and implemented. Do not count its historical savings again when considering reuse of compatible bond scenario inputs. [Curve report][H03]

The active-work review identified these particularly relevant scopes. States describe the inspected PR snapshots, not a guarantee against later concurrent updates.

| Work | Inspected state and scope | Consequence for this batch |
| --- | --- | --- |
| [#5040](https://github.com/rodoHasArrived/Meridian-main/pull/5040) | Draft: fixed offered-arrival integration, retained stress-history read candidate, Security Master diagnostics and scoped projection batching, ledger integrity benchmarking | Reuse its evidence; do not duplicate those changes or add its component savings together as independent gains. |
| [#5051](https://github.com/rodoHasArrived/Meridian-main/pull/5051) | Draft: reusable browser currency formatters | Do not redo formatter caching or claim its results as this batch's measurements. |
| [#5046](https://github.com/rodoHasArrived/Meridian-main/pull/5046) | Open: PostgreSQL open-reconciliation-break batching with ownership checks | Keep separate from strategy reconciliation's in-memory position/identity matching. |
| [#4800](https://github.com/rodoHasArrived/Meridian-main/pull/4800) | Open broad strategy, backtesting and OMS work | Same-project overlap with the selected strategy service must be disclosed; avoid rewriting its engine/runtime work. |
| [#5050](https://github.com/rodoHasArrived/Meridian-main/pull/5050) | Draft: scoped strategy/accounting receipt and statement evidence | Do not weaken or independently redesign receipt, acknowledgement or statement proof. |
| [#5039](https://github.com/rodoHasArrived/Meridian-main/pull/5039) | Merged: conflict-claimant retrieval, scoped rebuild reads and identifier inserts | Treat these as baseline capabilities. The remaining alias-write cost is a separate hypothesis. |
| [#5022](https://github.com/rodoHasArrived/Meridian-main/pull/5022) | Merged: journal header-first loading | Do not recreate its query optimization. |
| [#5024](https://github.com/rodoHasArrived/Meridian-main/pull/5024) | Merged: repeated retained stress-list reads | Preserve existing cache/validation behavior; cold reads remain a distinct #5040 concern. |
| [#5013](https://github.com/rodoHasArrived/Meridian-main/pull/5013), [#5063](https://github.com/rodoHasArrived/Meridian-main/pull/5063) | Open schema-recovery/WAL-related work | Avoid unrelated recovery or flush policy changes. |
| [#5062](https://github.com/rodoHasArrived/Meridian-main/pull/5062), [#5065](https://github.com/rodoHasArrived/Meridian-main/pull/5065), [#5066](https://github.com/rodoHasArrived/Meridian-main/pull/5066), [#5067](https://github.com/rodoHasArrived/Meridian-main/pull/5067), [#5068](https://github.com/rodoHasArrived/Meridian-main/pull/5068) | Active startup/migration-validation work at inspection | Leave migration validation semantics to that work; recheck exact-file overlap before any startup follow-up. |

The selected `ReconciliationRunService.cs` had no exact-file collision in the inspected open-PR filename lists. Its source-project overlap with #4800 still belongs in the draft PR. This is a dated overlap check, not an integration guarantee.

### Historical results retained as context, not new measurements

The December 24 startup report used a four-vCPU shared Linux VM, local PostgreSQL 16.16 and synthetic/empty data. It reported local healthy-response medians falling from 5,665 to 4,331 ms and from 5,811 to 4,484 ms in two five-run comparisons. It also reported roughly 12% more processor time and 20 MB more peak memory; the two-processor benefit was only about 5%. Windows interaction was not measured. [Historical startup results][H01]

The December 29 conflict-queue report measured the now-baseline claimant query and scoped rebuild changes. At 20,000 securities it reported two baseline medians of 879/941 ms and candidate medians of 243/246 ms. It also recorded about 14 commands per security remaining in scoped rebuilds, supporting measurement of alias/revision writes as a follow-up. The report explicitly did not measure peak memory, lock waiting or concurrent imports. [Historical conflict results][H02]

The December 25 curve report measured allocation-free bracket selection with exact decimal output controls. Its 44.44% `monthly-60` reduction belongs to that earlier implementation and baseline; it is not evidence that proposed bond scenario input sharing has the same effect. [Historical curve results][H03]

## Independent investigative coverage, A–U

This matrix distinguishes reviewed mechanisms and hypotheses from measured coverage. Broad source reconnaissance does not establish that every subsystem has been profiled.

| Pass | Source/evidence inspected and conclusion | Relevant opportunities / verification limit |
| --- | --- | --- |
| A — Startup | Bootstrapper, minimal configuration reader, startup report and active migration PR scopes; endpoint warm-up already exists. | O12. No new cold/warm host or first-interaction result in these sections. |
| B — Dependency/initialization | Repeated configuration preparation and shared service boundaries inspected; no evidence for speculative lazy-DI registration changes. | O12. Complete DI-graph construction/retention profile remains unmeasured. |
| C — Database | Security Master full-population fallbacks, alias-write loop, coupon period reads and relevant active query PRs reviewed. | O03, O18–O21. Actual plans/query counts are required before database changes. |
| D — Storage | Sealed replay validation, source capture, private spool and bounded pages inspected. | O08–O10. No retention, provenance, format compatibility or recovery shortcut proposed. |
| E — Historical processing | Replay preparation, parsing and immutable research input scope reviewed; active provider correctness work remains separate. | O08–O09. Acquisition throughput and provider-network latency remain unmeasured. |
| F — Streaming | Admission, batching, duplicate reservations, durability ordering, buffer reuse and sampled metrics inspected. | O16–O17. No new event/s throughput claim. |
| G — Memory | Repeated filtered arrays, per-record string/UTF-8 conversion, full catalog materialization and render preparation identified. | O01, O04, O08–O11, O14. Allocation must be measured rather than inferred from syntax. |
| H — Research/backtesting | Verified working-set replay and repeated strategy read preparation inspected; broad engine overlap identified. | O02, O05, O08–O09. Parallel runs must retain independent mutable state. |
| I — Financial calculation | Reconciliation identity matching, coupon close proofs, loan allocation matching and bond scenario preparation reviewed. | O01–O07. Decimal arithmetic, sequence and missing-information semantics remain authoritative. |
| J — Portfolio/ledger | Native accounting-position matching, period histories and class/book tie-out preparation inspected. | O01–O04, O06. No change to ledger integrity policy or posting transactions proposed. |
| K — Reporting | Read-model preparation, table preparation, fund tie-outs and liquidity ladders reviewed. | O06–O07, O14. Report rendering/export throughput is not newly measured. |
| L — Caching/invalidation | Preferred candidates reuse immutable inputs within one operation. Existing revision-sensitive caches are not replaced. | O01, O05, O08. No cross-account or cross-revision authoritative cache introduced. |
| M — Async/cancellation | Replay admission/source gates, async file capture, query timeout and browser request ownership inspected. | O09–O11, O13, O17. Native-query cancellation latency needs execution evidence. |
| N — WPF | Existing real layout/visual-count regression inspected; current lane is maintenance-only. | O15. Windows interaction cannot be inferred from Linux builds or source. |
| O — Web | Active/deferred request batches, memoized filtering, DOM caps/windowing, focus and scoped state handling inspected. | O13–O15. Browser interaction and production-bundle traces remain separate measurements. |
| P — Background coordination | Replay process admission and per-query analytics limits inspected; deferred browser work may compete with foreground requests. | O11, O13, O17. No scheduling-policy change without a mixed-load baseline. |
| Q — Scalability | Partition, accounting-position, alias, catalog and row populations identified as independent scaling axes. | O01, O08–O11, O18–O21. Test practical workstation envelopes, not hypothetical distributed scale. |
| R — Observability | Existing pipeline stages and total query timing reviewed; queue/setup separation may aid diagnosis. | O17. Finite stage labels; no paths/accounts/symbols as new metric dimensions. |
| S — Architectural subtraction | Remove repeated membership scans or reuse an already-built verified lookup before adding caching infrastructure. | O01–O04, O08. Avoid moving work into a more complicated background/cache subsystem. |
| T — Regression protection | Existing virtualization/financial tests and reusable benchmark/report patterns reviewed. | All selected changes need output/structural controls. Avoid CI wall-clock thresholds. |
| U — Original opportunities | Per-operation reuse of immutable identity/manifest evidence and compatible financial inputs can reduce redundant work. | O01, O05, O08. Compatibility, authorization and evidence revision remain part of identity. |

## Opportunity portfolio

**Status legend:** `Source hypothesis` means the repeated work is visible in source but its user impact has not been measured in this pass. `Prior measurement` identifies an earlier report rather than a new benchmark. `Selected for measurement` does not itself mean implementation or acceptance passed. Effort is relative: S = focused service/test change; M = several seams or meaningful failure-state coverage; L = broader behavior contract. Recurring maintenance describes the additional burden created by the proposal.

### O01 — Request-local reconciliation membership and identity indexes

**Workflow and evidence/status:** strategy-to-accounting reconciliation over wide portfolios and large trial balances; **measured baseline, selected for implementation**. `EnumeratePortfolioSecurityPositions` scans accounting positions with `Any` for every portfolio position and is called in more than one preparation path. `EnumerateSecurityScopes` filters/materializes accounting positions for each ledger line, then derives distinct security IDs. The initial exact-source baseline measured 420.2371 ms median at 5,000 positions; final paired results and their scope are in the [measurement report](runtime-reconciliation-performance-2026-12-29.md). [ReconciliationRunService.cs][S01]

**Proposal and smaller alternative:** build operation-local portfolio membership and `(symbol, financial account)` identity summaries for eligible ledger rows once, then use them in the existing traversal. The measured sparse-case regression narrowed the implementation: single-row requests retain a direct scan, smaller display populations index only requested symbols and stop when all are found, and wider populations use retained-symbol membership. A smaller change indexes only portfolio symbols. Do not add another grouping layer to an already-grouped contributor path.

**Expected effect:** remove repeated population scans and temporary arrays; benefits should grow with both positions and accounting rows. This predicts a complexity improvement, not an elapsed-time percentage.

**Risk, effort, maintenance:** S/M implementation and low recurring maintenance; medium financial risk if string or identity semantics drift. Preserve no-trim ordinal-ignore-case equality, null versus empty account, unit-or-multiplier eligibility, ambiguous/null retained identity, validation call order, output order and retained-empty versus absent evidence. No decimal formula changes.

**Measurement, acceptance and rollback:** benchmark the actual service preparation and complete relevant consumer using independently constructed portfolios/ledgers across small and large populations. Compare exact results and validator call sequence, include ambiguity and account-isolation cases, measure elapsed/allocation/CPU variability, and assert bounded enumeration structurally. Revert either index if it changes semantics or lacks meaningful representative benefit. New measurements and test counts must be reported separately.

### O02 — Avoid preparing a ledger projection that reconciliation replaces

**Workflow and evidence/status:** opening/running a strategy reconciliation; **source hypothesis**. `RunCoreAsync` first reads full run detail, whose reader captures ledger selection/summary and provenance, then requests an economic-cut ledger projection that replaces the initial ledger in the detail. [ReconciliationRunService.cs][S01] [StrategyRunReadService.cs][S02]

**Proposal and smaller alternative:** supply a purpose-specific read/preparation path that obtains the required cutoff once while retaining provenance inputs. The smaller alternative is to expose existing captured immutable ledger input so the cutoff projection does not reread it, if its revision and authorization contract permit reuse.

**Expected effect:** fewer reads and less duplicate ledger projection. It may save more than local matching if I/O dominates, but that remains unmeasured.

**Risk, effort, maintenance:** M; medium/high financial risk because cutoff, run identity, source revision and replay provenance can differ. Maintenance increases if two read-model contracts diverge. Same-project overlap with #4800 requires integration review.

**Measurement, acceptance and rollback:** count actual repository/ledger reads and compare full detail/provenance at ordinary, historical and missing cutoffs, concurrent revision changes and account boundaries. Accept only identical supported evidence with fewer measured reads; revert if historical provenance or missing-state behavior changes.

### O03 — Group coupon closing history by period once

**Workflow and evidence/status:** proving retained closing/reopening journals during coupon recognition; **source hypothesis**. `ResolveAsync` obtains period metadata per closing row, repeatedly filters the full history by period, verifies sequence and reconstructs the earlier income/expense prefix. [BondCouponRecognitionClosingHistory.cs][S03]

**Proposal and smaller alternative:** group immutable history by period and reuse period metadata within the call. The smaller alternative groups rows only, retaining every existing metadata read and proof calculation. Incremental balance maintenance is a larger, higher-risk follow-up.

**Expected effect:** less repeated history scanning and potentially fewer period queries when many closing rows share periods.

**Risk, effort, maintenance:** M; low recurring complexity for grouping, medium financial risk. Preserve sequence/duplicate validation, close and inverse reopening proof, decimal accumulation order, protected accounts, dimensions and book/cutoff boundaries.

**Measurement, acceptance and rollback:** many periods, multiple closes/reopens, large journal prefixes and invalid history; exact proof/exception equivalence and measured query counts. Accept reduced work with unchanged proofs. Revert if a malformed or incomplete close is accepted, or a legitimate reopen changes status.

### O04 — Group direct-lending allocation slices by receipt

**Workflow and evidence/status:** reconciling loan receipts to projected cash flows; **source hypothesis**. `BuildCandidates` scans all allocations for each receipt before sorting by allocation sequence and ID. [LoanCashReconciliation.cs][S04]

**Proposal and smaller alternative:** create a lookup scoped to the requested loan and cash-transaction ID, preserving each group's existing sort. Smaller alternative: filter allocations to the loan once, leaving receipt scans intact.

**Expected effect:** lower CPU/allocation as receipt and allocation populations grow; no change to maximum matching, split funding or held-cash rules.

**Risk, effort, maintenance:** S/M, low maintenance; medium financial risk from mixed-loan scope, invalid allocation sums or altered deterministic matching. Keep positive allocation checks, receipt bounds, sequence order, void status and settlement cutoff.

**Measurement, acceptance and rollback:** 100/1,000/10,000 receipts with multiple slices, wrong-loan/duplicate/invalid and unallocated cases; compare candidates, matching classifications and exact amounts. Accept a representative gain and structural bounded scans. Revert for any changed allocation ownership, ambiguity or unmatched-cash result.

### O05 — Reuse only compatible immutable bond scenario preparation

**Workflow and evidence/status:** portfolio scenario comparison; **source hypothesis**. `BondPortfolioWorkflowServices` calls the whole bond calculation for baseline and shocked cases, potentially re-resolving retained terms/curves and preparing common inputs. The curve interpolation hot path has already been optimized. [BondPortfolioWorkflowServices.cs][S05] [Earlier curve optimization][H03]

**Proposal and smaller alternative:** capture request-local immutable instrument/curve inputs only where scenario compatibility is proven. Smaller alternative: reuse an already-calculated settlement discount factor or sorted pillars within one valuation, without sharing scenario state.

**Expected effect:** less repeated resolution/preparation across scenarios; no additive claim on top of earlier curve savings.

**Risk, effort, maintenance:** M/L, medium maintenance; high financial risk if changed floating-rate flows, exercise assumptions, price authority, as-of/known-at dates or revisions reuse incompatible state. Preserve decimal precision and independent mutable calculation state.

**Measurement, acceptance and rollback:** portfolio size × scenario count matrix, independently calculated fixed/floating/callable examples, revised curve/terms and missing quotes; exact financial outputs, reader counts and concurrent-run isolation. Revert if any compatibility dimension is omitted or preparation savings do not justify the contract complexity.

### O06 — Prepare fund-unit ledger tie-out inputs once per book/cutoff

**Workflow and evidence/status:** existing multi-class fund register tie-out; **source hypothesis, lower current product priority**. `Compare` is invoked per class and repeats posted-history cutoff selection, reversal filtering, dealing/payment lookups and a scan of all classes' capital events. [FundUnitRegisterService.Ledger.cs][S06]

**Proposal and smaller alternative:** share immutable book/cutoff preparation across class comparisons while retaining class-specific distributions. Smaller alternative: compute the all-class dealt-event set once.

**Expected effect:** fewer full-history scans as class count grows.

**Risk, effort, maintenance:** M, low/medium maintenance; medium/high financial risk from reversal, investor, class and currency scoping. Preserve missing-versus-zero and unexplainable journals, line order and exact decimal amounts. Do not extend paused fund capabilities.

**Measurement, acceptance and rollback:** class × journal population matrix, reversals/rebooks, class and investor collisions, wrong functional currency, historical cutoffs; identical tie-out states and amounts. Defer implementation until workload importance is established; revert if shared preparation crosses scope or changes unexplained-item reporting.

### O07 — Group existing fund liquidity calls, receipts and dates

**Workflow and evidence/status:** existing fund capital liquidity ladder; **source hypothesis, lower current product priority**. `Build` filters calls per commitment and receipts per call, then filters horizon flows again for every ladder date. [FundCapitalLiquidityLadder.cs][S07]

**Proposal and smaller alternative:** operation-local call/receipt/date groupings using the existing comparison and ordering rules. Smaller alternative: group receipts only.

**Expected effect:** lower repeated scanning for many commitments, calls, receipts and flow dates.

**Risk, effort, maintenance:** S/M, low maintenance; medium financial risk if decimal summation order, null/unpriced amounts, currency, certainty, horizon inclusion or source digest changes. Preserve every existing validation/rejection path.

**Measurement, acceptance and rollback:** deterministic mixed-currency, partially funded and unpriced ladders with independent totals; compare rows, diagnostics and retained-input digest. Measure each selected grouping and total workload without adding overlapping gains. Revert if totals/order/digest differ or workload is too small to justify extra structures.

### O08 — Reuse the already-built sealed replay manifest lookup

**Workflow and evidence/status:** loading sealed research working sets with many partitions; **source hypothesis**. `ResolveSourceFilesAsync` builds an ordinal dictionary for canonical verified paths and uses it for complete hash checks. `ReadFileAsync` subsequently performs `VerifiedPartitions.Single` for each source to obtain sealed length. [JsonlReplayer.cs][S08]

**Proposal and smaller alternative:** carry resolved `(physical path, verified sealed length)` inputs through one replay invocation, reusing the verification lookup. Smaller alternative: build one local lookup before the source loop. Avoid mutable instance state shared by concurrent enumerations.

**Expected effect:** remove quadratic manifest searches; total speed may still be dominated by hashing and file reads.

**Risk, effort, maintenance:** S/M, low maintenance; medium integrity risk. Preserve ordinal path identity, canonical archive filtering, duplicate/missing rejection, logical-copy filtering, full hashes, live-source leases and cancellation.

**Measurement, acceptance and rollback:** 100/1,000/10,000 small partitions plus representative larger partitions, exact ordered event equivalence and all verification failures. Measure full verified replay and setup separately. Accept only a consequential complete-workload gain; revert if lookup savings are immaterial or read scope changes.

### O09 — Avoid UTF-16 round trips in historical JSONL replay

**Workflow and evidence/status:** multi-million-observation dataset loading; **source hypothesis**. The current path reads a line as a string, re-encodes UTF-8, checks envelope/quantity fields and deserializes. Stack/pooled byte buffers already reduce temporary arrays; the string/encoding round trip remains. [JsonlReplayer.cs][S08]

**Proposal and smaller alternative:** benchmark a bounded UTF-8 line reader over the existing capture stream that feeds the unchanged validation/deserialization contract. Smaller alternative: remove the legacy bare-bar fallback array copy through a supported span reader if that population matters.

**Expected effect:** lower allocation and encoding CPU per observation.

**Risk, effort, maintenance:** M, medium ongoing reader/format maintenance; medium/high integrity risk around BOM/UTF-8, newline variants, long/truncated lines, compressed input, exact quantities, line diagnostics and sealed live tails.

**Measurement, acceptance and rollback:** million-scale plain/compressed fixtures, cold/warm runs, malformed/oversized records and cancellation. Require exact events and failure classifications plus lower allocations and repeatable complete-reader improvement. Revert on compatibility drift, unbounded buffers or negligible gain.

### O10 — Reduce DuckDB catalog population cost while preserving fresh permissions

**Workflow and evidence/status:** repeated SQL exploration over a large local market-file catalog; **source hypothesis**. Each query creates an in-memory session, verifies current paths and file metadata, builds `allowed_paths`, creates a catalog table and inserts text SQL in 500-row batches. [DuckDbQueryService.cs][S10]

**Proposal and smaller alternative:** profile the stages, then compare a supported bulk appender for table population if that stage dominates. Smaller alternative: measure/tune the existing insert-batch size.

**Expected effect:** less SQL parsing/allocation and setup CPU, especially for small queries over large catalogs.

**Risk, effort, maintenance:** M, low/medium maintenance; medium authorization risk. Use the same freshly verified snapshot for both discovery and permissions; do not cache permission-bearing sessions or skip filesystem checks.

**Measurement, acceptance and rollback:** scalar and small catalog queries at 100/1,000/10,000+ files; exact results/types, allowed/denied paths, changed files and cancellation during setup. Accept meaningful setup and end-to-end improvement. Revert for permission/catalog mismatch or marginal benefit.

### O11 — Establish an aggregate analytical-query resource envelope

**Workflow and evidence/status:** concurrent research queries beside foreground interaction/ingestion; **source hypothesis**. DuckDB limits each session, with defaults of 512 MB and two threads, and opens a session per query. The inspected service has no aggregate active-session gate; endpoint rate limiting alone does not prove a process-wide memory bound. [DuckDbQueryService.cs][S10]

**Proposal and smaller alternative:** measure concurrency/native cancellation, then add bounded admission only if aggregate interference warrants it. Smaller alternative: a reusable concurrency/cancellation benchmark that establishes the envelope without runtime policy changes.

**Expected effect:** predictable peak resources and better foreground latency, potentially lower analytical throughput or longer queue waits.

**Risk, effort, maintenance:** M, medium policy maintenance; risk of unfair admission, cancellation leaks, deadlocks and false running/progress states. Do not invent a priority policy over financially consequential work.

**Measurement, acceptance and rollback:** 1/2/4/8 concurrent synthetic queries with an interactive control workload; active-session count, working set, CPU, throughput, latency and cancellation both queued/running. Accept bounded resources and documented trade-offs; revert if starvation, stranded work or unjustified throughput loss appears.

### O12 — Reuse compatible startup configuration inputs

**Workflow and evidence/status:** cold host startup; **source hypothesis with older trace context**. Minimal application configuration, logging configuration and deployment resolution are followed by authoritative prepared configuration loading. These readers have different tolerance/validation behavior. [SharedStartupBootstrapper.cs][S12] [SharedStartupHelpers.cs][S12b]

**Proposal and smaller alternative:** reuse one immutable byte/document snapshot among compatible startup consumers. Smaller alternative: share only raw bytes for logging/mode discovery while leaving prepared configuration intact.

**Expected effect:** fewer file reads/parses. The older report attributed about 0.2 seconds of trace time to configuration; that is not a current result. [Startup report][H01]

**Risk, effort, maintenance:** M, medium ownership maintenance; medium operational risk from changed failure order, tolerant/strict semantics, configuration updates and credential retention. Authorization/readiness checks remain mandatory.

**Measurement, acceptance and rollback:** repeated cold/warm process trials, read/parse counts and time to useful response; missing/malformed/access-denied files and edits during startup. Accept repeatable net benefit with identical validation/outcomes. Revert if snapshot reuse hides an update or changes safe readiness.

### O13 — Bound optional inactive-workspace bootstrap work if interference is measured

**Workflow and evidence/status:** browser first useful interaction and early navigation; **source hypothesis**. `useWorkstationData` already loads primary entries first, then issues its deferred batch through `Promise.allSettled`; the catalog contains 27 datasets. [use-workstation-data.ts][S13]

**Proposal and smaller alternative:** measure deferred-phase interference and, if justified, limit only its concurrency or load optional datasets on navigation. Smaller alternative: add network/interaction profiling while retaining current behavior.

**Expected effect:** lower request bursts and smoother foreground interaction; subsequent navigation may become slower.

**Risk, effort, maintenance:** M, medium lifecycle maintenance; medium access/UX risk from stale counts, delayed feature gates, error suppression and cross-scope responses. Reuse existing ownership, cancellation and refusal handling.

**Measurement, acceptance and rollback:** production-bundle traces with deterministic slow endpoints, time to primary usefulness, active requests, navigation and stale-result tests; session/account switches and 401/403 controls. Accept improved foreground behavior with explicit loading states. Revert if authorization or correctness is delayed, or gains simply move latency to normal navigation.

### O14 — Reuse table preparation for unchanged loaded data

**Workflow and evidence/status:** search/resize of large financial tables; **source hypothesis**. `TableWorkbench` scans rows for empty columns during render and derives/lowercases row search text per query. Filtering itself is memoized, but its dependencies can still require full-population work. [table-workbench.tsx][S14]

**Proposal and smaller alternative:** profile preparation separately from DOM rendering; memoize empty-column state or compatible derived search text against immutable inputs where beneficial. Smaller alternative: memoize only emptiness evaluation.

**Expected effect:** less main-thread work on resize, search and unrelated state updates; added derived data consumes memory.

**Risk, effort, maintenance:** S/M, low/medium maintenance; medium presentation risk if in-place input mutation, locale/search semantics, missing-value handling or export selection invalidate assumptions.

**Measurement, acceptance and rollback:** 1,000/10,000/50,000 loaded rows; interaction/preparation time, allocations and exact filtered/sorted/exported results. Accept repeatable improvement and correct invalidation. Revert for stale totals, missing/zero confusion, memory growth or negligible interaction benefit.

### O15 — Protect actual table responsiveness using existing virtualization

**Workflow and evidence/status:** large browser tables and maintained WPF blotter; **preventive source hypothesis**, not evidence of absent virtualization. Existing browser windowing/DOM caps and WPF container-count tests already cover key structure. [Browser table][S15] [Browser tests][S15b] [WPF tests][S15c]

**Proposal and smaller alternative:** measure a real high-volume consumer and fix only demonstrated misuse of existing bounds. Smaller alternative: extend meaningful structural container assertions and record a physical workstation interaction envelope. WPF work stays within maintenance policy.

**Expected effect:** prevent unbounded visual creation and guard usable interaction; no universal FPS/latency claim.

**Risk, effort, maintenance:** M for real interaction harness, S for targeted structural test; low/medium maintenance. Preserve variable-height/wrapped content, accessibility, full-set counts, focus, selection and explicit show-all behavior.

**Measurement, acceptance and rollback:** actual browser/Windows paint, scroll and keyboard traces on synthetic financial rows; complete totals/labels and bounded visuals. Accept a demonstrated consumer improvement or justified reproducible protection. Revert any rendering change that hides evidence or harms accessibility.

### O16 — Measure batch-local duplicate membership before indexing it

**Workflow and evidence/status:** duplicate-heavy streaming reconnect bursts; **source hypothesis**. `IsBatchLocalClaim` linearly scans current held reservations to distinguish same-batch duplicates from unresolved external claims. Default bounded batches may make this cost immaterial. [EventPipeline.cs][S16]

**Proposal and smaller alternative:** only after measuring the bottleneck, maintain consumer-local membership alongside reservations. Smaller alternative: retain the scan and add a realistic duplicate-burst benchmark.

**Expected effect:** fewer scans at high duplicate ratios/larger batches; likely low priority at ordinary batch sizes.

**Risk, effort, maintenance:** M despite small code size; medium/high recovery maintenance. Stale membership after release/retry can create premature suppression, silent loss or deadlock. Recheck active WAL/recovery PR overlap.

**Measurement, acceptance and rollback:** exact admitted/persisted/suppressed populations, cross-batch claims, release/retry, sink/WAL faults, cancellation and restart; throughput/allocation under fixed offered arrivals. Accept material gain only with all durability semantics intact. Revert immediately for changed event evidence or negligible benefit.

### O17 — Separate resource wait and setup timing with bounded diagnostics

**Workflow and evidence/status:** diagnosing slow research/analytics under mixed load; **preventive source hypothesis**. Replay admission/source gates and sort preparation are distinct stages; DuckDB reports aggregate elapsed time that includes permissions/catalog setup and execution. [Replay][S08] [Spool][S08b] [DuckDB][S10]

**Proposal and smaller alternative:** add finite-stage timings only where observed bottlenecks need explanation: admission wait, source-gate wait, verification, preparation and execution. Smaller alternative: instrument the benchmark harness first.

**Expected effect:** diagnostic capability; no direct runtime speedup is claimed.

**Risk, effort, maintenance:** S/M, low recurring burden if stage labels are fixed; risks are sensitive identifiers, unbounded cardinality, measurement overhead and conflating queued with executing work.

**Measurement, acceptance and rollback:** deterministic contention and no-contention controls; bounded metric cardinality, stable measurement population and overhead comparison. Accept useful attribution with negligible overhead. Remove unused instrumentation or any labels containing account/file/symbol identities.

### O18 — Read only held Security Master projections for account notices

**Workflow and evidence/status:** contract notices for one account; **source hypothesis**. `ListAsync` obtains held IDs, then loads every active security before retaining those held. [SecurityContractNoticeService.cs][S18]

**Proposal and smaller alternative:** reuse `ISecurityProjectionBatchReader.GetProjectionsAsync` for held IDs, with the existing supported fallback. Smaller alternative: preserve current query and establish query/population diagnostics first.

**Expected effect:** data/query/allocation scale with holdings instead of the entire universe for the scoped case. Unscoped notices still need their own complete-population behavior.

**Risk, effort, maintenance:** S, low maintenance; medium correctness risk if missing IDs disappear silently or inactive/held semantics change. Preserve holdings cutoff, active-only rule, null/no-holdings distinctions, the count of nonzero holdings without a `SecurityId`, notice/gap order and cancellation.

**Measurement, acceptance and rollback:** small account in 1,000/20,000/100,000-security universes, missing/inactive IDs and revised holdings; exact notices/gaps and reader counts. Accept bounded scoped retrieval and meaningful endpoint benefit. Revert if existing missing-authority disclosure, supported notices or unscoped coverage changes.

### O19 — Narrow profile-filter Security Master search before materialization

**Workflow and evidence/status:** searching securities by asset profile; **source hypothesis**. Ordinary search delegates to the store; profile-filter search loads the full universe, filters, sorts and takes the requested page. [SecurityMasterQueryService.cs][S19]

**Proposal and smaller alternative:** add a scoped store query that preserves the full profile predicate. Smaller alternative: perform a conservative SQL asset-class prefilter and retain authoritative in-memory profile matching.

**Expected effect:** fewer loaded projections and lower allocation when the asset class/profile is selective.

**Risk, effort, maintenance:** M, medium maintenance; medium search correctness risk from aliases, normalization, null/missing profile fields, sorting and page boundaries. A coarser prefilter may over-read but must never omit a match.

**Measurement, acceptance and rollback:** selective/nonselective profiles and multilingual identifiers across growing universes; compare complete ordered matches and every page against baseline. Measure plans/rows/query duration/allocation. Revert for a missed match, changed pagination or poor broad-query behavior.

### O20 — Bound factor-drift candidate retrieval before per-security history

**Workflow and evidence/status:** reviewing structured-credit factor drift; **source hypothesis**. The route loads all securities, filters `StructuredCredit`, orders by security ID, applies a clamped cap and builds history per selected candidate. [SecurityMasterEndpoints.cs][S20]

**Proposal and smaller alternative:** retrieve the same ordered/capped candidate set in SQL, then preserve existing history evaluation. Smaller alternative: asset-class filtering only. Keyset pagination or batched history is a separate contract/change, not automatically part of this optimization.

**Expected effect:** fewer materialized unrelated securities; per-candidate history cost remains.

**Risk, effort, maintenance:** S/M, low/medium maintenance; medium correctness risk from status inclusion, cap/truncation semantics, deterministic Guid order and dated observations.

**Measurement, acceptance and rollback:** sparse/dense structured-credit universes and cap boundaries; identical ordered candidates, drift results and partial/truncated disclosure, actual query plans/counts. Revert if limit/order/status behavior changes or endpoint time is dominated elsewhere with no material gain.

### O21 — Batch remaining Security Master alias/revision writes

**Workflow and evidence/status:** projection rebuilds/updates with multiple aliases; **source hypothesis supported by prior command-count measurement**. Alias replacement contains per-alias inserts; the earlier merged conflict/rebuild pass reported about 14 commands per security remaining after identifier batching. [PostgresSecurityMasterStore.Aliases.cs][S21] [Prior report][H02]

**Proposal and smaller alternative:** batch alias and revision writes inside the same caller-owned transaction. Smaller alternative: batch current alias rows while leaving history writes untouched until separately measured.

**Expected effect:** fewer round trips and SQL commands; gains likely depend strongly on alias count/network latency and must be measured locally rather than assumed.

**Risk, effort, maintenance:** M, medium persistence maintenance; high relative financial-history risk. Preserve canonical transaction ownership, alias sequence/revisions, conflict checks, deferred publication, rollback and historical queries.

**Measurement, acceptance and rollback:** real disposable PostgreSQL, alias-count × security-count matrix, competing updates, rollback/restart and exact retained alias history. Compare commands and end-to-end rebuild duration including write overhead. Revert for history/publication differences or insufficient net benefit. No new index is proposed without plan/write-cost evidence.

## Seven ranked measurement priorities

This is **source-based triage**, not a fabricated ranking by measured milliseconds. Rank combines current W15 workflow importance, plausible population scaling, confidence in removing redundant work, financial risk, implementation/maintenance burden and overlap. The lead report's controlled results determine whether O01 is retained and may reorder follow-ups.

| Rank | Opportunity | Why it comes first | Dependency and definition of done |
| --- | --- | --- | --- |
| 1 | **O01 — Reconciliation membership/identity preparation** | Direct reconciled-holdings/financial-evidence value; clear repeated scans; request-local, no new I/O/cache authority; selected for a coherent batch. | Establish exact equivalence contract first; actual service benchmark and focused financial regressions must demonstrate meaningful benefit. No change to validation count/order or ambiguous evidence. |
| 2 | **O18 — Scoped contract notices** | Account workflow currently pays for the universe; an existing batch-reader seam offers a small implementation. | Verify held-ID/missing/inactive behavior and measure endpoint/query populations. Preserve complete unscoped path. |
| 3 | **O03 — Coupon close-history preparation** | Entity-book correctness and close workflows matter early; repeated scans/period reads have a clear bounded reuse boundary. | Independent close/reopen proof cases and actual reader counts. Group only immutable input within the call. |
| 4 | **O08 — Sealed replay input lookup reuse** | Reuses an already-built verified structure, low recurring complexity, benefits many-partition research. | Prove complete replay improvement after accounting for unchanged full hashes and I/O. Reject a lookup-only microbenchmark victory. |
| 5 | **O19 — Profile-filter search prefilter** | Common Security Master workflow; full-universe materialization is a clear scaling hypothesis. | Differential matching/pagination and query-plan evidence; conservative candidate superset. |
| 6 | **O14 — Table preparation reuse** | Browser is the lead operator lane; interaction benefit can be measured without changing financial calculations. | Real component/production-bundle measurements and immutable-input invalidation tests; exact exports/totals. Avoid #5051 formatter overlap. |
| 7 | **O04 — Loan allocation candidate grouping** | Existing financial reconciliation with a narrow deterministic preparation seam; smaller scope than shared scenario caching. | Receipt/allocation population baseline, exact matching and ambiguity controls; pursue when direct-lending workload size justifies it. |

O09 and O10 are strong scale-oriented follow-ups if replay/catalog setup proves dominant, but carry more format/authorization complexity. O02 may remove substantial I/O yet needs a stronger cutoff/provenance contract and overlap reconciliation. O05, O11 and O21 need more extensive correctness/concurrency measurement. O06/O07 remain lower under the current principal-office direction. O15/O17 can supply justified preventive capability where direct optimization is not yet supported. O16 should not outrank consequential workloads without a measured duplicate-burst bottleneck.

## Selection and rollback discipline

Select one substantial workload or a small complementary batch after measuring the baseline. The proposed reconciliation batch changes only how the current read path prepares membership/identity evidence; it must continue to invoke the same validators and emit the same financial/evidence outcomes. Do not combine it with cutoff/provenance restructuring, posting-policy changes, background scheduling or a cross-request cache.

Record controlled before/after samples, build/runtime/environment, exact dataset generation, warm-up/cache state, repetitions, elapsed/allocation/CPU/GC observations and limitations in the results section. Report every failed, skipped and unexecuted validation truthfully. If a candidate does not show useful benefit, narrow or remove it. If a financial defect emerges, identify it separately and do not change financial behavior under an optimization label. Rollback should restore the original preparation path without any data migration or retained-evidence deletion.

[G01]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/AGENTS.md
[G02]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/docs/ai/solo-developer-workflow.md
[H01]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/benchmarks/results/host-startup-2026-12-24/README.md
[H02]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/benchmarks/results/conflict-queue-2026-12-29/README.md
[H03]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/benchmarks/results/curve-valuation-2026-12-25/README.md
[S01]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Strategies/Services/ReconciliationRunService.cs
[S02]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Strategies/Services/StrategyRunReadService.cs
[S03]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.FinancialOperations/Ledger/BondCouponRecognitionClosingHistory.cs
[S04]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Application/DirectLending/LoanCashReconciliation.cs
[S05]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Instruments/FixedIncome/BondPortfolioWorkflowServices.cs
[S06]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.FinancialOperations/PrivateCapital/FundUnitRegisterService.Ledger.cs
[S07]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Ledger/FundCapitalLiquidityLadder.cs
[S08]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Storage/Replay/JsonlReplayer.cs
[S08b]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Storage/Replay/JsonlReplayer.Spool.cs
[S10]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Storage/Query/DuckDbQueryService.cs
[S12]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Application/Composition/Startup/SharedStartupBootstrapper.cs
[S12b]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Application/Composition/Startup/SharedStartupHelpers.cs
[S13]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Ui/dashboard/src/hooks/use-workstation-data.ts
[S13b]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Ui/dashboard/src/hooks/use-polled-read.ts
[S13c]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Ui/dashboard/src/lib/quotes-stream.ts
[S14]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Ui/dashboard/src/components/meridian/table-workbench.tsx
[S15]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Ui/dashboard/src/components/meridian/ui-kit-primitives.tsx
[S15b]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Ui/dashboard/src/components/meridian/ui-kit-primitives.virtualization.test.tsx
[S15c]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/tests/Meridian.Wpf.Tests/Views/PositionBlotterPageVirtualizationTests.cs
[S16]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Application/Pipeline/EventPipeline.cs
[S18]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Application/SecurityMaster/SecurityContractNoticeService.cs
[S19]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Application/SecurityMaster/SecurityMasterQueryService.cs
[S20]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Ui.Shared/Endpoints/SecurityMasterEndpoints.cs
[S21]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Storage/SecurityMaster/PostgresSecurityMasterStore.Aliases.cs
