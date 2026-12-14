# Repository quality review — 2026-12-05

**Status:** dated review; selected tooling and runtime improvements verified within stated scope
**Owner:** core-team
**Reviewed:** 2026-12-05

This record reviews `origin/main` at `34cd3074db14cda033e2bf054c07ec48660ab8b9`.
It records observations and a bounded implementation, not production certification or a second
roadmap. Current delivery status remains in the [roadmap registry](../roadmap/README.md).
The [module map](../architecture/module-map.md), [source registry](../source/README.md) and
[documentation ownership contract](../documentation-ownership.md) remain authoritative.

## 1. Executive assessment

Meridian has useful financial and infrastructure boundaries, central dependency management,
explicit source-documentation controls and substantial subsystem testing. Its size alone does
not justify a repository reorganization. The more credible opportunities are completing existing
engineering safeguards and fixing lifecycle ownership in specific read/monitoring workflows.

The initial batch makes focused validation recommendations reliable across Windows and POSIX
hosts. Inspection found native path derivations mixed with normalized repository paths in
`build/python/cli/validation_plan.py`. That can omit .NET test owners and exact Node tests on
Windows, or produce incorrect browser targeting. Unowned .NET sources also lack sufficiently actionable
coverage guidance. The batch changes this developer utility, its regression tests and guidance;
it does not change financial behavior, persistence, production configuration or CI governance.

Initial implementation: **138 focused Python tests passed**. The expanded implementation and
integration results are recorded in sections 9 and 12.
The associated draft PR and final task report retain subsequent generation/publication evidence
and hosted status; this source record is not an approval or a claim that the full gate passed.

The user subsequently authorized **projection lifetime, monitoring behavior, navigation completeness
and architecture-test gaps in this same draft PR**. The expanded implementation is Level 2:
it changes shared runtime failure/cancellation/lifetime behavior and architecture safeguards,
while preserving financial calculations, authoritative state, tenancy and public payloads.
Baseline findings below retain their original evidence; section 9 records the expanded disposition.

## 2. Reviewed baseline

| Item | Verified baseline / limitation |
| --- | --- |
| Date and base | 2026-12-05; fetched `origin/main`, commit `34cd3074db14cda033e2bf054c07ec48660ab8b9` |
| Starting checkout | Clean branch `work`, initially `86a1689f20a6590c1e7f8310d742fd2bc1dd72ed`; advanced by creating the feature branch from fetched main |
| Implementation branch | `codex/repository-quality-tooling`; no unrelated working-tree edits at start |
| .NET | `global.json`: SDK `10.0.100`, `latestMinor` roll-forward; installed Linux SDK `10.0.100` |
| Applications | C# and F#; ASP.NET host/CLI, React/Vite/TypeScript browser workstation, active Windows WPF workstation, MCP host |
| Dependencies and storage | Central NuGet versions in `Directory.Packages.props`; npm manifests/lockfiles; Python tooling; PostgreSQL adapters, WAL and retained evidence paths |
| Structure | 45 production .NET project manifests; 20 test project manifests; navigation adds the browser as a source entry, yielding 46 source entries |
| Declared references | Raw XML inspection found 199 declared reference entries and no union-graph cycles; this is not evaluated MSBuild evidence |
| Available tools | Git/GitHub CLI, Python, Node/npm, .NET SDK; Linux cannot execute WPF runtime acceptance |
| Baseline tests | 100 targeted Python tests passed: 32 validation-planner tests and 68 build-profile/environment/runner tests |
| AI metadata | Inventory check passed, 312 entries; skill-package validation passed, 15 packages |

Open pull requests inspected before selection: #3930 financial visualization, #3928 Plaid
fail-closed behavior, #3927 shared desktop gap contract, #3924 PostgreSQL template rename race,
and #3894 WPF hygiene. A publication recheck also found #3931 trading-authority consolidation;
the initial tooling batch had zero selected-file overlap. The authorized runtime expansion overlaps
#3931 only in disjoint Ui.Shared README prose; its incoming changes are described below.
Publication rechecks also inspected #3934/#3935 statement work. #3934 shares Ui.Shared project
ownership but neither statement PR edits the selected runtime/navigation/guard implementations.

Recent merged work includes #3929 screenshot refresh, #3918 strategy/OMS brainstorm, #3884
accounting gaps, #3922 real gap repair and #3923 fail-closed provider capability policy.
The [November remediation record](plans/review-remediation-2026-11-12.md) and
[December platform follow-ups](plans/platform-review-follow-ups-2026-12.md) were compared with
current source. Their historical test results were not relabeled as current validation.

Integration update: `main` advanced to `d542f2bfeb5607e38e87a7fcb67e7fce62bd1ee0`
while the expansion was validated (#3930 visualization and #3933 CI metrics). The feature branch
merged that revision. The only incoming Ui.Shared production change adds the family-office
read-permission mapping; it does not alter provider projections or monitoring. Generated health
conflicts were seeded by the repository resolver. The combined Ui.Shared module matches neither
parent fingerprint, so its README/combined source was explicitly reviewed and only that fingerprint
was refreshed. Other baseline drift was retained. At that intermediate pin, clean-main fingerprints
had 27 pre-existing findings and the branch left 26, introduced none, and still altered module
inputs only for Platform and Ui.Shared.
These counts distinguish upstream review repairs from this PR's work.

A final integration pins `51ad64246082f902b5ee4f5bfa3e0a730eba6280` (#3931). Its trading,
backtest and brokerage changes are inherited from main, not authored by this review. Only disjoint
Ui.Shared README paragraphs overlap our files; both sets are retained. No project references,
projection implementation, Platform monitoring or selected guard changes arrived. The combined
Ui.Shared source/README was reviewed and its fingerprint refreshed again with scoped tooling.
Clean final-main fingerprints have **31 pre-existing findings**; this branch leaves **28**, adds
none and changes module inputs only for Platform and Ui.Shared. Final validation includes relevant
upstream execution/brokerage/Covered Call tests alongside our selected suite.

## 3. Repository architecture and organization

| Responsibility | Current owner / important boundary |
| --- | --- |
| Host, CLI/API and composition | `Meridian`, `Meridian.Application`; compose services rather than establish another source of financial truth |
| Security identity and terms | Security Master application services and Contracts; Instruments interprets economics keyed by security identity; ReferenceData owns classifications/templates |
| Market data and providers | ProviderSdk contracts, Infrastructure adapters, Application acquisition/reconciliation, Storage archival/WAL; provider observations are not reconciled accounting truth |
| External connectivity | DataIntegration credentials/GL/OAuth adapters and provider-specific Infrastructure code; authorization and uncertain external outcomes remain explicit |
| Research and strategies | Strategies, Backtesting/Backtesting.Sdk, QuantScript and isolated worker; simulated outcomes and promotion evidence remain distinct from live authority |
| Orders and risk | Execution/Execution.Sdk own authoritative OMS and gateway contracts; Risk owns pre-trade controls; neither Execution nor Backtesting references Application in the raw graph |
| Portfolios and entities | PortfolioRecords and Entities own their record/hierarchy concerns; projected positions are distinct from posted journals |
| Accounting, financing and treasury | Ledger/FSharp.Ledger own balanced immutable journals; FinancialOperations owns governed preparation/close/reconciliation; direct-lending/F# and instrument projections retain specialized meanings |
| Reporting and evidence | Reporting, Reporting.ReadModels, Audit and Documents compose retained source evidence without acquiring posting authority |
| Persistence | Storage primitives and Storage.Accounting business adapters; retained migrations and compatible output paths remain intact |
| Operator surfaces | WPF and browser use Ui.Services, Ui.Shared, Workstation.Abstractions and shared Contracts; UI parity is active work, not a claim of complete parity |
| Operations and automation | Platform monitoring/leases, ProcessIsolation, launcher/supervisor/setup, build/python and build/scripts; CI checks remain merge authority |

Observed strengths: Contracts is a reference-free leaf; raw financial-owner references do not
point to UI projects; Reporting.ReadModels and Workstation.Abstractions already establish useful
lower seams. Source READMEs, source hashes, ADRs and generated registries provide explicit owners.

Maturity differs by workflow. Active projects and registration do not prove production readiness.
For example, the module map identifies factor-paydown preparation as composed but awaiting an
operator route. WPF parity, shared reporting contracts and audit discoverability have existing
follow-up plans. No provider, accounting or deployment certification was attempted here.

Ui.Shared remains broad: its manifest has 26 project entries and existing growth ratchets and a
[decomposition plan](plans/ui-shared-decomposition-plan.md). This is acknowledged debt, not a
new reason for a wholesale project shuffle. Thin projects that protect plugin identity, financial
authority, process isolation or independently testable read models should not be merged by count.

## 4. Engineering-quality findings at the reviewed baseline

- **Confirmed portability defect:** normalized paths are later converted with native `Path` in
  planner ownership comparisons and sibling-test derivation. On Windows the resulting separators
  disagree with repository keys. Existing POSIX tests do not characterize that host difference.
- **Confirmed coverage-communication gap:** linked or projectless .NET sources can receive no
  matched owner; the planner is intentionally not an MSBuild evaluator and must say so explicitly.
- **Confirmed navigation incompleteness:** 18 source entries lack curated seeds; the generated
  dependency list contains 100 of 198 direct source-reference edges. Full `projectIndex` already
  exists, but `build_dataset()` still computes dependencies from seeded projects only.
- **Confirmed lifecycle risks from source inspection:** provider projection pumps are unbounded
  and not stopped by early enumeration exit; alert/timer async work has incomplete lifetime
  ownership. These require dedicated synthetic lifecycle tests before refactoring.
- **Confirmed cancellation distinction:** `HealthCheckAggregator` catches caller cancellation
  in its generic failure path, producing unhealthy status rather than preserving cancellation.
- **Incomplete preventive tests:** ProviderSdk namespace guards omit compatibility namespaces;
  Reporting.ReadModels compiled-reference guards do not cover unused evaluated project edges.
- **Documentation signal debt:** structure validation passes with 619 warnings. This is not 619
  product defects. `--summary` currently prints all findings, making the signal hard to consume.
- **Dependency hygiene strength:** inspected project package references use central versions;
  no inline-version cleanup is justified. No current vulnerability or licensing audit was run.
- **Security scope:** no credentials were requested, exposed or committed. This pass is not a
  security scan; authentication, tenant isolation and live-finance controls were not altered.

### Professional workflow lenses

These are evidence-organizing perspectives, not claims of human specialist approval.

| Perspective | Workflow and evidence-backed disposition |
| --- | --- |
| First-time developer / AI agent | Find owners and validation from navigation; P01-P03 fix host-dependent recommendations, P09-P10 address measured missing routing edges |
| Experienced maintainer / solo developer | Change one owner and test consumers; preserve incremental profiles, avoid broad moves, continue the existing Ui.Shared plan (P15) |
| Financial-domain architect | Preserve Security Master → economics → candidate preparation → immutable journal authority; no consolidation of financially distinct models |
| Quantitative research developer | Locate Backtesting/Instruments dependencies; navigation omits that direct edge (P09); simulation/live admission remain separate |
| Investment-accounting developer | Follow FinancialOperations/Ledger owners and shared deterministic fixtures; P03 makes linked-fixture validation uncertainty visible |
| Provider-integration developer | Maintain plugin identities and current calendar contracts; retain compatibility namespaces, correct stale calendar prose in P16 |
| Desktop / web developer | Use shared contracts and exact browser tests; P02 preserves targeting; native WPF proof still needs Windows |
| Persistence / database engineer | Retain Storage.Accounting linked paths and migrations; no schema or financial-data cleanup is justified |
| Test / QA engineer | Preserve test discovery, source fingerprints and explicit uncertainty; P13-P14 close demonstrated architecture-guard blind spots |
| Security reviewer | Keep central package controls and authorization boundaries; no fresh vulnerability scan or external penetration test is claimed |
| Build / deployment engineer | Honor SDK, generation and hooks; P01-P03 repair recommendations without changing hosted gate policy or deployment permissions |
| Technical documentation specialist | Preserve source-of-truth ownership; P09-P12 address navigation and diagnostic gaps without another documentation system |
| Production operator | Distinguish cancellation from unhealthy providers and observe async work; P04-P08 require separate runtime lifecycle tests |

## 5. Deprecated and obsolete asset assessment

No asset is selected for removal. Absence of direct references was not treated as proof of death.

| Classification | Assessment |
| --- | --- |
| Already removed | November 25 enum aliases, reporting aliases, calendar compatibility members and Security Master bridges are recorded in the [dead-code inventory](dead-code-inventory.md); do not rediscover them as current code |
| Deprecated prose | ProviderSdk README still describes removed session-only calendar members; update it in a focused source-doc review, not by deleting supported calendar behavior |
| Required compatibility | ProviderSdk's Infrastructure namespaces preserve plugin identities; Storage.Accounting's linked source and migration/output paths preserve existing consumers |
| Active despite old question | MCP is an active net10.0 host with read-only ledger routing/tests; issue #2746's retirement question needs disposition, not automatic deletion |
| Historical evidence | Dated audits, immutable WAL evidence packets, reviewed source hashes and historical migrations must remain meaningful and intact |
| Unverified candidates | Broader Python utility retirement, inactive services and old configuration require call-site, packaging, dynamic-loading and active-PR evidence before removal |

## 6. Improvement portfolio

The initial 18 opportunities were consolidated before selecting implementation. Effort is
qualitative. Acceptance describes a useful result; rejection conditions prevent cosmetic churn.
For unchanged contracts, ordinary source rollback is sufficient and no data migration is proposed.

### P01 — Keep repository path identities portable (selected)

**Category/evidence/problem:** developer infrastructure; `validation_plan.py` ownership uses `str(Path(project).parent)`
against slash-normalized paths, allowing Windows owner omissions. **Proposal/benefit/alternative:** derive logical paths
with `PurePosixPath`, native paths only for I/O; preserve transitive test selection. Alternative: normalize every native
conversion, which retains more error-prone conversion points. **Effort/maintenance:** small; no dependency/framework.
**Risk/compatibility/migration:** tooling only, schema 1 retained, no financial or persisted change.
**Minimum/accept/reject:** characterize nested/transitive/F# ownership across path flavors; accept matching commands and
source IDs; reject a Linux-only assertion that cannot expose the defect.

### P02 — Preserve exact Node, browser and Python test selection (selected)

**Category/evidence/problem:** testing/build; native sibling/parent derivations in Node/browser selection and unittest
arguments can lose exact matches or emit nonportable repository paths. **Proposal/benefit/alternative:** use the same
portable logical-path rule across all consumers; regress source-to-test and direct-test inputs. Alternative: broad
suites everywhere, at higher feedback cost. **Effort/maintenance:** small, complementary to P01, existing unittest
fixtures. **Risk/compatibility/migration:** no execution by recommendation; existing POSIX output retained.
**Minimum/accept/reject:** verify exact argv and fallback only when a sibling test is absent; reject recommendations
that silently broaden a known exact match or invent unavailable tests.

### P03 — Explain unowned and linked .NET source coverage (selected)

**Category/evidence/problem:** preventive developer experience; `tests/Shared` and other linked sources do not
necessarily live below a project, and raw ProjectReference ownership cannot infer Compile/Import inclusion.
**Proposal/benefit/alternative:** emit actionable manual-coverage guidance; state uncertainty. Alternative: evaluate
MSBuild, a larger execution and dependency commitment. **Effort/maintenance:** small; warning/test only.
**Risk/compatibility/migration:** additive warning, no schema change or implied test coverage.
**Minimum/accept/reject:** shared/projectless fixture names the unresolved source and manual follow-up; reject inferring
nonexistent owners.

### P04 — Own provider-projection pump lifetimes (implemented in authorized expansion)

**Category/evidence/problem:** reliability; `Ui.Shared/Services/ProviderDataReadModelService.cs:92-151` uses unbounded
boolean invalidation channels, caller-token-only pumps and a fault-losing continuation; early consumer exit does not
stop workers. **Proposal/benefit/alternative:** own linked cancellation and awaited pump completion; consider coalescing
projection notifications. Alternative: retain unbounded semantics with explicit lifetime cleanup first.
**Effort/maintenance:** medium, fewer orphan workers. **Risk/compatibility/migration:** preserve tenant filtering and
projection semantics; no persisted migration. **Minimum/accept/reject:** deterministic early-break, fault and
cancellation fixtures; reject coalescing authoritative events or changing cross-tenant visibility.

### P05 — Preserve caller cancellation in health aggregation (implemented in authorized expansion)

**Category/evidence/problem:** cancellation; `Platform/Monitoring/Core/HealthCheckAggregator.cs:111-128` translates
caller cancellation through generic failure; timeout coverage exists but caller-token coverage is missing.
**Proposal/benefit/alternative:** separate caller cancellation from probe timeout/failure and test both. Alternative:
explicitly document cancellation-as-unhealthy if an operator requirement supports it. **Effort/maintenance:** small;
existing health API. **Risk/compatibility/migration:** observable cancellation change requires explicit review; no
finance or storage migration. **Minimum/accept/reject:** cancelled caller is distinguishable from timeout; reject
accidentally suppressing genuine unhealthy results or changing timeout policy.

### P06 — Own backpressure-alert timer work (implemented in authorized expansion)

**Category/evidence/problem:** concurrency/resources; `Platform/Monitoring/BackpressureAlertService.cs:105-110` discards
timer tasks; state changes precede awaited webhook delivery and `_lastAlertTime` follows it; Dispose at 265-270 only
stops the timer. **Proposal/benefit/alternative:** serialize/own ticks and define drain/cancellation behavior.
Alternative: one explicit background worker. **Effort/maintenance:** medium; bounded lifecycle instead of overlapping
callbacks. **Risk/compatibility/migration:** preserve alert thresholds and retry meaning, no financial effects or
migration. **Minimum/accept/reject:** blocked-send overlap and disposal tests; reject sleep-based tests or silent alert
loss.

### P07 — Consolidate alert dispatch and own asynchronous delivery (implemented in authorized expansion)

**Category/evidence/problem:** code duplication/reliability; `Platform/Monitoring/Core/AlertDispatcher.cs:65-66`
discards async delivery; `PublishAsync` at 77-127 repeats stats/history and ignores its token.
**Proposal/benefit/alternative:** one recording/delivery path with explicit sync/async behavior, cancellation and
failure observation. Alternative: preserve sync best-effort semantics with an owned queue. **Effort/maintenance:**
medium; removes repeated bookkeeping. **Risk/compatibility/migration:** preserve ordering and exactly-once local
recording; no financial mutation or migration. **Minimum/accept/reject:** one notification recorded once with observed
failures; reject hidden retries.

### P08 — Define webhook overload behavior before bounding its queue (Next)

**Category/evidence/problem:** operational capacity; `DataIntegration/Monitoring/ConnectionStatusWebhook.cs:44-49` has
an unbounded queue, although worker ownership and shutdown draining are already sound. **Proposal/benefit/alternative:**
choose an explicit overflow policy, then add bounded capacity and metrics. Alternative: retain queue with backlog
diagnostics until real load evidence supports a policy. **Effort/maintenance:** medium; introduces
capacity/configuration. **Risk/compatibility/migration:** notification delivery contract needs review; no automatic
dropping of authoritative evidence. **Minimum/accept/reject:** deterministic saturation/drain tests; reject arbitrary
drop semantics.

### P09 — Publish complete source dependencies in navigation (implemented in authorized expansion)

**Category/evidence/problem:** architecture/discoverability; `generate-ai-navigation.py` builds its graph from 28
curated records; 98 of 198 source-reference edges are omitted despite the full index. **Proposal/benefit/alternative:**
build source edges from `projectIndex`; retain curated routes. Alternative: clearly expose raw index references only.
**Effort/maintenance:** small-medium; no new inventory. **Risk/compatibility/migration:** verify MCP graph consumers; no
runtime financial change. **Minimum/accept/reject:** unseeded-source fixture appears exactly once in graph, tests
excluded; reject reimplementing the already complete inventory added by #3775.

### P10 — Route financial work to authoritative owners (implemented in authorized expansion)

**Category/evidence/problem:** documentation/AI navigation; FinancialOperations, Instruments, Reporting, Identity and
other source entries remain unseeded, and their changes map to `Unmapped`. **Proposal/benefit/alternative:** add three
useful accounting/economics/reporting routes over existing source metadata and verified READMEs. Alternative: link users
to the module map. **Effort/maintenance:** medium; curated routing requires upkeep. **Risk/compatibility/migration:**
keep financial meanings and existing navigation contracts; no migration. **Minimum/accept/reject:** representative tasks
find correct owners/tests; reject a duplicate hand-maintained source registry or keyword inflation.

### P11 — Make documentation summary output bounded (Next)

**Category/evidence/problem:** tooling; `validate-docs-structure.py:112` accepts `--summary` as a no-op; 619 warnings
produce approximately 27,000 tokens despite summary mode. **Proposal/benefit/alternative:** counts, all errors, bounded
warning samples and full-output guidance. Alternative: use existing `--top-level` scope. **Effort/maintenance:** small;
CLI regression tests. **Risk/compatibility/migration:** exit codes, strictness and full diagnostics unchanged; no
financial impact or migration. **Minimum/accept/reject:** summary is bounded while errors remain actionable; reject
hiding findings.

### P12 — Diagnose malformed navigation project XML (Experiment)

**Category/evidence/problem:** preventive tooling; navigation's `parse_project_references()` returns `[]` on XML parse
error, indistinguishable from no references. No current malformed project was found. **Proposal/benefit/alternative:**
actionable generator diagnostic with project path. Alternative: let the build detect malformed XML.
**Effort/maintenance:** small if generator already touched. **Risk/compatibility/migration:** may make generation
stricter; no runtime change or migration. **Minimum/accept/reject:** malformed fixture reports unknown graph instead of
empty success; reject as standalone priority if build diagnostics already satisfy the actual workflow.

### P13 — Cover ProviderSdk compatibility namespaces in boundary guards (implemented in authorized expansion)

**Category/evidence/problem:** architecture tests; `LayerBoundaryTests.cs:114-135` selects exact `Meridian.ProviderSdk`,
missing Infrastructure compatibility namespaces and SDK subnamespaces. **Proposal/benefit/alternative:** select the
owning assembly and prove historical-namespace inclusion. Alternative: evaluated-project reference guard.
**Effort/maintenance:** small, existing test. **Risk/compatibility/migration:** preserve binary type identities; no
financial/public change. **Minimum/accept/reject:** injected forbidden edge fails for legacy-namespace fixture and real
SDK passes; reject namespace renaming or tests that only mirror their selector implementation.

### P14 — Enforce reporting leaf boundaries against evaluated references (implemented in authorized expansion)

**Category/evidence/problem:** preventive dependency protection; `ReportingReadModelBoundaryTests.cs:24-35` uses
compiled assembly references, missing unused/imported ProjectReference edges. Existing `ProjectReferenceGraph` already
protects other owners. **Proposal/benefit/alternative:** reuse it for forbidden reporting edges. Alternative: keep the
lower-cost compiled guard with its stated limit. **Effort/maintenance:** small-medium, MSBuild-evaluation runtime.
**Risk/compatibility/migration:** no API/financial/state change. **Minimum/accept/reject:** unused/imported forbidden
fixture fails, current Debug/Release graph passes; reject high test cost without incremental protection.

### P15 — Continue bounded Ui.Shared extraction (Later)

**Category/evidence/problem:** architectural subtraction; 26 manifest entries, service growth ratchets and the existing
decomposition plan demonstrate broad ownership. **Proposal/benefit/alternative:** move one closed pure-reader cluster
into its established owner, migrate callers and remove duplicate implementation. Alternative: retain placement until the
seam stabilizes and improve navigation. **Effort/maintenance:** medium per cluster, temporary forwarders.
**Risk/compatibility/migration:** Level 2; preserve authorization, exact projections, type identities and JSON; source-
only migration. **Minimum/accept/reject:** both UIs pass shared fixtures without host dependency; reject broad moves.

### P16 — Retire stale calendar compatibility prose (Next adjunct)

**Category/evidence/problem:** documentation drift; ProviderSdk README says `GetSessionsAsync`, `TradingCalendarRequest`
and `TradingSession` remain obsolete seams, but they were removed November 25. **Proposal/benefit/alternative:**
describe live provenance-complete calendar members and link the migration matrix. Alternative: explicitly historical
removal note. **Effort/maintenance:** small. **Risk/compatibility/migration:** removal already occurred; no new contract
change or migration. **Minimum/accept/reject:** README matches interface and reviewed module hashes; reject hand-edited
generated outputs or unsupported claims about old persisted artifacts.

### P17 — Reconcile the MCP retirement question with active implementation (Next triage)

**Category/evidence/problem:** obsolete backlog/discoverability; #2746 asks whether MCP is retired, but current host,
README and `LedgerToolRoutingTests` document active authenticated read tools. **Proposal/benefit/alternative:** owner
dispositions the old question using current source, then audits stale references individually. Alternative: retain issue
as explicitly unresolved history. **Effort/maintenance:** small triage, medium consumer audit.
**Risk/compatibility/migration:** no server retirement or API change without its own review; no migration here.
**Minimum/accept/reject:** one current owner/status reference; reject speculative deletion or a competing status
registry.

### P18 — Extend governed-action reads before adding audit stores (Later, existing)

**Category/evidence/problem:** evidence ownership; December platform follow-ups document many separate retained audit
stores and limited cross-store search. **Proposal/benefit/alternative:** one read-only adapter from an existing source
with exact provenance. Alternative: source-specific links. **Effort/maintenance:** medium; adapters require upkeep.
**Risk/compatibility/migration:** Level 2, preserve tenancy, source IDs and distinct approval/posting authority;
additive DTO only, no store migration. **Minimum/accept/reject:** negative authorization and lineage fixtures pass;
reject a new shared mutable financial/audit source of truth or conflating different decisions.

### P19 — Reconcile pre-existing reviewed-source hash drift (new validation finding)

**Category/evidence/problem:** documentation governance; clean Git-baseline materialization and the
validator's own fingerprint functions identify stale reviewed hashes before this expansion.
**Proposal/benefit/alternative:** review each affected owner against its accepted baseline, correct
README/source drift and refresh only genuinely reviewed module entries. Alternative: retain explicit
failed evidence while coordinating that review. **Effort/maintenance:** medium to large, owner-scoped
batches; prevents review evidence from being mistaken for generated actual hashes.
**Risk/compatibility/migration:** no financial code change is implied; never bulk-bless hashes to
clear CI. **Minimum/accept/reject:** prove baseline provenance and no newly introduced drift outside
the two changed modules; reject blanket `--write` without corresponding source review.

## 7. Ranked priorities at initial selection

| Rank / horizon | Recommendation | Why it outranks alternatives |
| --- | --- | --- |
| 1 / Now | P01-P03 portable, honest validation recommendations | Demonstrated cross-platform omission in a shared developer workflow; small source-only scope, direct deterministic acceptance, no financial migration |
| 2 / Next | P04 provider projection lifetime | Concrete producer lifetime and fault-observation risks; protect a shared read workflow before cosmetic organization |
| 3 / Next | P05-P07 monitoring cancellation/task ownership | Related explicit reliability defects; more review needed because observable cancellation/delivery behavior changes |
| 4 / Next | P09-P10 navigation completeness | Measured missing edges and domain routes; reuse existing metadata rather than add documentation infrastructure |
| 5 / Next | P13-P14 complete architecture guards | Prevent repeat coupling without changing production boundaries; evaluated-graph runtime must remain proportionate |
| 6 / Next | P11/P16 bounded diagnostics and current contract prose | Cheap workflow improvements, but less consequential than omitted validation or orphan work |
| 7 / Later | P15/P18 existing domain/evidence convergence plans | Potentially valuable, but broader authorization, compatibility and review costs justify independent staged batches |

P08 needs an overload policy before coding. P12 is an experiment, not a demonstrated broken
checkout. P17 is owner triage. Leave financial model distinctions, plugin compatibility namespaces,
retained migrations, source-hash review and useful lower projects unchanged.

## 8. Selected implementation batch and authorized expansion

Initial theme: reliable cross-platform focused validation recommendations. P01-P03 form one substantial,
coherent developer-tooling improvement, supported by regression tests and existing-guide updates.

Before: slash-normalized inputs are compared with host-native derived paths; exact test selection
can diverge by host; linked/unowned source coverage is ambiguous. After: logical identities remain
POSIX throughout selection/argv construction, filesystem access remains native, and uncertain
.NET ownership produces explicit manual-coverage guidance.

Affected: `build/python/cli/validation_plan.py`, `tests/scripts/test_validation_plan.py`, existing
focused-validation guidance, this dated review and its navigation link. No production project,
package, database, deployment or protected CI governance file is selected.

Contract: preserve read-only recommendations, traversal/symlink protections, source hashes,
warm-profile behavior, Windows/WPF limitations, hosted final gates and schema version 1.
No financial calculations, state owners, API payloads or persisted artifacts change. No migration;
ordinary source-commit revert is sufficient rollback. MSBuild Compile/Import inference, runtime
refactors, dependency updates, speculative deletions and broad formatting are explicit exclusions.

Definition of done: tests exercise Windows logical path behavior, exact polyglot argv, transitive
owners, unowned/shared sources and no command execution; separate AI critique is resolved; docs
match implementation; required local checks are honestly recorded; commit/push/draft PR respect
hooks and generation controls. Independent human review remains required by the task.

### Expanded same-PR implementation contract

The user added P04-P07, P09-P10 and P13-P14. Preserve scope/provenance selection and snapshot
calculation, provider type identities, existing navigation route contracts, alert filters/history,
financial authority and existing timeouts. Explicit changes: watch failures surface; early consumer
exit cancels/drains subscriptions; pending invalidations coalesce; caller health cancellation
propagates; alert waits may cancel without cancelling tokenless handlers; backpressure checks are
single-flight and async disposal drains admitted work. No migration or financial mutation.
Source-commit rollback remains sufficient. Both runtime modules update their existing README and
source registry; only their reviewed source fingerprints may be refreshed. The original batch's
runtime exclusions do not apply to this subsequently authorized scope. No other portfolio item is
silently added. Separate AI review and executed regression coverage precede publication.

## 9. Completed implementation

The selected utility and runtime changes are implemented and passed focused tests. Native Windows
execution remains unperformed. Final generation and publication evidence accompanies the draft PR;
full local aggregate validation remains prerequisite-blocked as recorded below.

| Selected item | Intended completed change | Status / evidence |
| --- | --- | --- |
| P01 | Pure POSIX logical ownership and derived path identities | Implemented; portable logical path fixtures pass |
| P02 | Exact Node/browser/Python recommendations across hosts | Implemented; exact-argv regressions pass |
| P03 | Actionable warning for unowned/linked .NET sources | Implemented; warning regressions pass |
| Regression protection | Synthetic workspace tests; preserve no-execution and path guards | 138 focused tests passed across six modules |
| Documentation | Existing guide updated, review linked and evidence reconciled | Existing guide updated; dated report linked; no new source of roadmap truth |

### Expanded implementation disposition

| Item | Implemented change / owner | Acceptance and limits |
| --- | --- | --- |
| P04 | `ProviderDataReadModelService` shares one watch owner, capacity-one invalidations, first-failure selection and awaited pump cleanup | Deterministic request/optional-provider break, burst, source/snapshot fault, callback-failure and tenant-cancellation fixtures; cooperative providers still required |
| P05 | `HealthCheckAggregator` separates caller cancellation, cooperative timeout, provider failure and invalid configuration | Original unhealthy response for invalid timeout retained; unprompted provider cancellation is not invented timeout evidence |
| P06 | `BackpressureAlertService` reserves one admitted check and exposes shared async shutdown drain | Reentrant stop and slow webhook scenarios; synchronous `Dispose` initiates/observes shutdown, `DisposeAsync` waits and surfaces drain failure |
| P07 | `AlertDispatcher` records and dispatches through one path and observes each async handler | Both publish surfaces retain filters/counts; pre-cancel records nothing, later cancellation ends only caller wait and late faults stay observed |
| P09 | Navigation edges derive from full source `projectIndex` | 198 declared source edges instead of 100; test edges excluded; still XML inventory, not MSBuild evaluation |
| P10 | Three financial routes derive six owners from the canonical source registry | Accounting, instrument economics and reporting route/consumer fixtures; seven existing route identities retained; 12 source entries remain intentionally uncurated but graph-visible |
| P13 | ProviderSdk and Infrastructure predicates select full runtime assembly identities; Contracts shares the corrected Infrastructure target | Compatibility and nested namespaces characterized through real dependency edges; no public type rename |
| P14 | Reporting leaf checks five forbidden owners in Debug/Release using one graph traversal | Imported/unused negative fixtures; single-target helper API preserved; compiled identity/reference assertions retained |

The final artifact audit found that general maintained regeneration does not refresh AI navigation.
The three canonical navigation outputs were explicitly regenerated. Existing current-repository
tests now also check committed edges and route payloads, ignoring volatile timestamps/history,
and report the full separate refresh command on drift. The guide documents that ownership.

New runtime fixtures cover 14 projection cases and 15 monitoring cases; architecture adds seven
cases. Final execution results are recorded below. Reviews corrected a throwing-cancellation-callback
drain/fault-precedence defect, a shutdown false-success/unobserved-fault path, and invalid-timeout
classification. Test compilation corrected the `System.Type` / ArchUnit loader-name ambiguity.
No known material review finding is left unresolved; executed validation remains the acceptance gate.

## 10. Removed or consolidated assets

No file, package, project, financial record, migration, public type or compatibility adapter is
removed. P01/P02 consolidate logical path interpretation. P04 removes the two unowned watch-pump
paths; P07 removes duplicated recording/dispatch bookkeeping. P06 replaces overlapping timer work
with one admitted owner. No old/new parallel implementation, new framework or dependency remains.
The separate obsolescence findings remain triaged opportunities, not deletions in this batch.

## 11. Before-and-after engineering evidence

| Measure | Before | After / required proof |
| --- | --- | --- |
| Logical path derivation | Native `Path` conversions mixed with slash keys | Portable logical derivation replaces selected native conversions |
| Windows ownership | Source parent can fail slash-prefix comparison | Synthetic nested/transitive/F# path-flavor fixtures pass |
| Exact script/browser proof | Native sibling/parent names can miss exact tests | Exact sibling selection and explicit missing-test fallback fixtures pass |
| Unknown .NET coverage | Generic warning, linked sources not inferred | Actionable warning fixture passes; no owner invented |
| Financial authority | Existing financial owners | Unchanged; no new project, package, adapter or financial state owner |

Expanded evidence: source graph edges 100 → 198; curated routes seven → ten; projection refresh
backlog unbounded → one invalidation; duplicate alert recording paths two → one; backpressure
admission overlapping → one active check. SDK guards and Infrastructure targets cover actual full assembly identities instead of one
namespace or a vacuous simple-name predicate, and reporting checks evaluated references rather than compiled use alone.

Added complexity includes explicit shutdown/failure precedence, an additive async-disposal surface,
a multi-target overload on the existing graph helper, registry-backed route selection and regression
fixtures. These remove orphaned work, silent failure and missing coverage without another framework.
 No measured
performance, defect-rate or maintenance-hour savings are claimed. Benefit is demonstrated by
correct recommendation contracts and clearer uncertainty, not deleted lines or test counts.

## 12. Validation results

Pre-integration runtime/navigation/guard validation: **138 .NET tests passed, zero failed or skipped**. Production
Ui.Shared build (including Platform) passed with 340 warnings in unchanged files and zero errors.
Combined Python navigation, cleanup policy, recommendation, context/brief and CI collector checks:
110 passed after final main integration; the earlier selection had 82 passed;
existing navigation-generator checks: five passed. Source README validation: zero errors/warnings.
The two changed source-module hash entries were reviewed and refreshed using scoped tooling. The first executed
.NET run passed 131/137 cases; six guard failures exposed empty assembly predicates and missing
normal source assets. Predicates were corrected without disabling positive-match checks, and the
standard restore prerequisite for evaluated graph checks is now documented. The pre-integration rerun passed all 138 cases, including all new SDK and reporting guards. The validator's own functions were also run against clean Git-archive materialization:
32 reviewed-hash drifts existed in the original source baseline. Before main integration, source/README fingerprints
differed from that original baseline only for Platform and Ui.Shared; scoped review/refresh resolved
three findings, leaving **29 pre-existing drifts and zero new ones** at that stage. The initial global command
reported 30 errors because the source registry's generated input manifest also needed regeneration.
Required regeneration repairs that input manifest; unrelated accepted fingerprints remain untouched.
This is failed global validation, not a pass or permission to bypass required hosted checks.

Final integrated .NET command (exit 0; build succeeded and **276 tests passed, zero failed/skipped**):

```bash
python3 build/python/cli/buildctl.py test --project tests/Meridian.Tests/Meridian.Tests.csproj --configuration Release --isolation-key repository-quality-runtime --skip-restore --queue --task-id repository-quality-final-integration --verbosity quiet --filter 'FullyQualifiedName~MonitoringReliabilityTests|FullyQualifiedName~HealthCheckAggregatorTests|FullyQualifiedName~AlertDispatcherTests|FullyQualifiedName~BackpressureAlertServiceTests|FullyQualifiedName~ProviderDataProjection|FullyQualifiedName~LayerBoundaryTests|FullyQualifiedName~ReportingReadModelBoundaryTests|FullyQualifiedName~ProjectReferenceGraphTests|FullyQualifiedName~WorkstationTableViewRegistrationTests|FullyQualifiedName~ExecutionWriteEndpointsTests|FullyQualifiedName~BrokerageExecutionRegistrationRecoveryTests|FullyQualifiedName~CoveredCallBacktestServiceTests' --property CreateHardLinksForCopyLocalIfPossible=true --property CreateHardLinksForCopyFilesToOutputDirectoryIfPossible=true
```

Both normal source assets and isolated assets were restored. Initial restore hit local disk capacity;
disposable caches were relocated and restore succeeded. Hard-link copy flags reduce local output
duplication without changing compilation or checks. The final whitespace verification exited 0
with workspace-load warnings. The full `bash scripts/ci.sh` was reattempted and remained blocked
by the same PowerShell/actionlint and pinned-Python prerequisites; targeted success is not a full
local or hosted gate pass. Native Windows and live-provider verification remain unperformed.

Final `51ad642460` integration passed **276 .NET tests**, zero failed/skipped, including the
projection/monitoring/guard cases and relevant inherited execution/brokerage/Covered Call cases.
The test project and its full production reference closure compiled successfully. These tests
do not certify every trading behavior inherited from main.

Additional integration evidence: the `d542f2bfeb` pin passed **146 .NET tests**, zero failed/skipped,
including the new family-office read-permission regression. The upstream visualization fix resolves
the earlier FinancialValue failures: `npm --prefix src/Meridian.Ui/dashboard run test --
src/components/meridian/financial-value.test.tsx` passed all **16 tests**, exit 0. This focused
recheck does not establish a full browser-suite pass.

Post-implementation evidence is separated from baseline checks below. Subsequent generation,
publication and hosted results are retained in the associated draft PR and task report.

| Exact command / inspection | Result |
| --- | --- |
| `git fetch origin main` | Exit 0; established the reviewed SHA above |
| `python -m unittest tests.scripts.test_validation_plan` | Baseline: 32 passed; included in final six-module run |
| `python3 -m unittest tests.scripts.test_validation_plan tests.scripts.test_build_profiles tests.scripts.test_buildctl_environment tests.scripts.test_buildctl_validation_runner` | Baseline: 100 passed, including the 32 planner tests; exit 0 |
| `python3 build/scripts/docs/check-ai-inventory.py --summary` | Baseline pass, 312 entries |
| `python3 build/scripts/docs/validate-skill-packages.py` | Baseline pass, 15 packages |
| `python3 build/scripts/docs/validate-docs-structure.py --summary` | Exit 0; 619 warnings (617 lifecycle, two transitional); 471 authored docs checked |
| `python3 build/scripts/docs/check-ai-navigation-freshness.py` | Exit 0; reported four days old |
| `python3 -m unittest tests.scripts.test_roadmap_source_docs.RoadmapSourceDocsTests.test_installed_runtime_is_discoverable_with_its_ownership_docs -q` | Exit 0; one passed |
| `python .codex/skills/meridian-code-architecture/scripts/architecture_surface.py --path src/Meridian.ProviderSdk --summary` | Exit 0; one target, zero violations |
| Raw XML project graph / navigation comparison | 45 .NET source/20 test manifests; no raw union cycles; navigation omits 98/198 source edges; not MSBuild-evaluated |
| `python -m unittest tests.scripts.test_validation_plan tests.scripts.test_task_context tests.scripts.test_task_brief tests.scripts.test_build_profiles tests.scripts.test_buildctl_environment tests.scripts.test_buildctl_validation_runner` | Exit 0; 138 passed after review fix |
| `python3 -m compileall -q build/python/cli/validation_plan.py tests/scripts/test_validation_plan.py`; `git diff --check` | Both exit 0; all 81 local Markdown targets in edited guides exist (anchors not validated) |
| `python3 build/scripts/docs/validate-docs-structure.py --top-level engineering --top-level development --summary` | Exit 0; 122 existing warnings including this review |
| `dotnet format whitespace Meridian.sln --verify-no-changes` | Exit 0; workspace-load warnings, not a production build |
| `bash scripts/ci.sh` | Exit 1 in prerequisites: missing pwsh/actionlint, PyYAML 6.0.3 versus 6.0.4 and Pillow 12.3 versus 13.0; full lanes did not run |
| `python build/python/cli/buildctl.py regen --fix` | Initial attempt failed at TypeScript command (127) during concurrent npm reinstall; the original sequential rerun completed. Expanded final generation is recorded with publication in the draft PR. |
| Initial `bash scripts/ci.sh --lane verify-fast` | Exit 1: three `financial-value.test.tsx` axe `label-content-name-mismatch` assertions failed before main integration; lint and strict TypeScript passed, .NET phase was not reached. Browser files then matched the initial baseline. Upstream #3930 subsequently fixed those failures; the focused 16-case recheck passed after integration. Full verify-fast was not rerun or claimed green. |
| Separate post-implementation AI review | Windows absolute-path helper defect corrected; subsequent architecture review found no material outstanding issue; reviewer targeted 70 tests passed |
| Baseline hosted results (`gh run view 47362653119 --repo rodoHasArrived/Meridian-main --json jobs`) | .NET, browser and integration jobs succeeded; docs/workflows and aggregate failed (docs/generated freshness steps). Baseline CodeQL succeeded. New branch checks are separate and reported in the PR. |

No broad financial, live-provider, PostgreSQL migration, Windows runtime, licensing or vulnerability
audit was performed. The original P01-P03 batch changed no .NET production source; the authorized expansion does. Full `scripts/ci.sh` was attempted but prerequisite-blocked; no zero-test run counts as validation.
Native Windows tests were not run; logical path-flavor fixtures executed on Linux.

## 13. Draft pull request

Publication evidence belongs in the associated draft PR and final task report: confirmed draft
status, base `main`, head `codex/repository-quality-tooling`, published commit, selected source/test/guidance files and generated outputs,
and observed hosted status. The existing draft is [PR #3932](https://github.com/rodoHasArrived/Meridian-main/pull/3932); its head and hosted results are verified after publication, not predicted here.
Risk classification: **Level 2 shared runtime/architecture** after the user-authorized expansion, with review conducted in Deep
Review mode. Evidence is synthetic; no live financial activity occurred. Independent AI critique
does not replace independent human review. Do not approve, merge or mark ready for review.

## 14. What should remain unchanged

- **Distinct financial authorities:** OMS, portfolio projections, accounting acceptance and immutable
  journals encode different facts. Reconsider only with explicit economic/authority requirements.
- **ProviderSdk compatibility namespaces:** protect compiled plugin identities. Reconsider only
  with versioned consumer inventory and migration, not directory symmetry.
- **Storage.Accounting linked source/migration paths:** preserve compile ownership and established
  packaging/history. A physical move needs explicit consumer and persisted-artifact evidence.
- **Reporting.ReadModels / Workstation.Abstractions:** useful existing extractions with boundary
  tests and type forwarding. Small project size is not a reason to collapse them.
- **Reviewed hashes and evidence manifests:** generated actual hashes are not review approval;
  retained evidence bytes and dates must not be rewritten to clear a checker.
- **Both UI lanes and central dependency management:** shared contracts protect state consistency;
  Windows-specific implementation remains justified, and central versions prevent local drift.

## 15. Rejected or deferred improvements

Rejected: wholesale repository reorganization, cosmetic namespace renames, blanket package updates,
new generic abstraction frameworks and deletion based on missing direct references. No evidence
justifies their compatibility/review cost here. Existing full project enumeration is already
implemented by #3775; the remaining graph/routing discovery gaps are addressed by this expansion. Do not repeat resolved gap-repair (#3922),
drawdown (#3921) or phase-0 observability (#3882) findings as current defects.

Deferred: P08, P11-P12 and P15-P18 still need separate acceptance evidence, ownership coordination
or policy decisions. P04-P07, P09-P10 and P13-P14 are implemented by the authorized expansion;
their runtime changes are explicit above.
Ui.Shared extraction must continue its existing plan; audit-read convergence must preserve source
and authorization semantics. No unresolved financial decision is concealed as cleanup.

## 16. Remaining technical-debt roadmap

| Horizon | Independently reviewable follow-up |
| --- | --- |
| Immediate | Complete expanded validation and independent human review; correct any in-scope hosted findings before any separately authorized merge |
| Completed in this PR expansion | Provider projection lifetime; monitoring cancellation/task ownership; navigation graph and financial routes; SDK/reporting guard gaps |
| Small adjuncts | Correct calendar prose with source-hash review; make docs summary useful; disposition MCP retirement question |
| Migration/policy dependent | Webhook overload semantics; explicit forwarder retirement and extraction compatibility decisions |
| Strategic | Continue existing Ui.Shared decomposition and governed evidence-read adapters with tenant/provenance tests |
| Experiment | Malformed-project navigation diagnostics; reconsider only when generator work or workflow evidence justifies it |
| Preserve | Financial distinctions, retained migrations/evidence, plugin identities, source-hash review, useful domain/test layers |

This is a dated portfolio, not a new delivery registry. Promote accepted follow-ups into existing
issues or roadmap records through their owner rather than maintaining parallel status here.

## 17. Assumptions, blockers and open questions

The raw graph is not evaluated MSBuild; conditional IB smoke references and imported Compile
items need separate evaluation if selected. Pure logical-path fixtures can prove separator
semantics on Linux but do not certify Windows runtime integration. Projection notifications now
coalesce current-state refresh requests; the separate webhook overload policy remains deferred. Plugin and historical
artifact compatibility should follow maintained contracts until a full consumer audit says otherwise.

Full local aggregate validation is blocked or failed as recorded above; subsequent generation,
publication and hosted evidence must be read with the associated PR. No
credentials or live accounts are required for this engineering-quality/runtime batch. If a required command
is blocked, retain the exact reason and do not replace it with an assumed pass. Required GitHub
checks and independent human review remain enforceable before any separately authorized merge.
