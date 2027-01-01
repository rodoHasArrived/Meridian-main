# Research and execution implementation progress

- **Status** — Phase 1 merged. Phase 2 implemented in the browser workstation, pending review.
- **Owner** — Strategy Analytics
- **Reviewed** — 2027-01-01

Use the [ten-phase plan and API contract](research-execution-modernization.md) and the
[validation record](research-execution-validation.md) together. Before continuing, fetch
`origin/main`, locate the merged implementation and rerun the focused tests. The baseline
for Phase 1 was `bfbfa048ed640335c9fbdf8c46f39c33f5974863`. A pull request or an AI review
does not certify live operation.

Commit `f2bca0df8b` introduced Phase 1 on the feature branch. Commit `9870dadf7d`
integrated upstream revision `0c3d162ec9` without changing the feature patch. If the PR
was squashed, locate the code by the file links below.

The [integrated checks](research-execution-validation.md#integrated-checks-on-december-31)
cover the implementation at `77cc54bd90`. The focused suites, database rehearsal and
full browser suite passed. The remaining local failure groups passed on separate reruns.
[PR #5128](https://github.com/rodoHasArrived/Meridian-main/pull/5128) merged as
`6ed5e08827`. [Meridian CI](https://github.com/rodoHasArrived/Meridian-main/actions/runs/52935945391)
succeeded for that change. Phase 2 started from `774d9152be` on main. The scoped project,
attempt, result and lineage APIs were present. No new backend or migration was needed.
The branch incorporated the dashboard dependency updates at `c9704a692a` and the
historical data routing changes through `5e0aac67a3` before the full rerun.
All four [local validation lanes](research-execution-validation.md#local-gate-results)
passed at `5ae9191791`. The branch then integrated main through `ecb0945c27` at
`e6865bd48a`. The research workspace files were unchanged by that merge.

## Handoff

| Scope | Current state | Code to open first |
| --- | --- | --- |
| Phase 1 projects | Scope-owned, revisioned projects with editable hypothesis, tags, linked definitions and baseline. CAS protects edits and archive. | [Service](../../../src/Meridian.Backtesting/StrategyBuilder/ResearchProjectService.cs), [store](../../../src/Meridian.Backtesting/StrategyBuilder/ResearchProjectStore.cs) |
| Phase 1 experiments | Scoped immutable inputs, explicit parent, saved revision and parameters. Optional historical source by evidence ID. | [Models](../../../src/Meridian.Backtesting/StrategyBuilder/ResearchModels.cs), [artifact registry](../../../src/Meridian.Strategies/Artifacts/StrategyArtifactRegistry.cs) |
| Phase 1 attempts | Native backtest, explicit record and reproduction in the same worker as walk-forward studies. Separate successful result and terminal receipt. | [Worker](../../../src/Meridian.Backtesting/StrategyBuilder/StrategyBuilderStudyRunService.Research.cs), [operations](../../../src/Meridian.Backtesting/StrategyBuilder/ResearchProjectService.Attempts.cs), [persistence](../../../src/Meridian.Backtesting/StrategyBuilder/ResearchProjectStore.Attempts.cs) |
| Phase 1 lineage | Exact evidence, check, artifact and scoped strategy history lookups. Distinct reproduction source links. No execution link is inferred. | [Lineage](../../../src/Meridian.Backtesting/StrategyBuilder/ResearchProjectService.Lineage.cs), [publisher](../../../src/Meridian.Backtesting/StrategyBuilder/StrategyBuilderRunPublisher.cs) |
| Phase 1 client | Source-generated Builder JSON, shared workstation endpoints, generated route literals and typed HTTP functions. | [Routes](../../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ResearchProjects.cs), [browser API](../../../src/Meridian.Ui/dashboard/src/lib/api/research-projects.api.ts) |
| Phase 2 navigation | Strategy library, route-backed selection, contextual palette, inspector and tool handoffs. | [Feature](../../../src/Meridian.Ui/dashboard/src/features/strategy-workspace/), [shell integration](../../../src/Meridian.Ui/dashboard/src/app.tsx) |
| Phase 2 research | Saved rules, historical snapshots, project edits, experiment creation, attempts, results and source links. | [Builder workspace](../../../src/Meridian.Ui/dashboard/src/features/strategy-workspace/builder-workspace.tsx), [record reads](../../../src/Meridian.Ui/dashboard/src/features/strategy-workspace/builder-data.ts) |
| Phases 3–6 | Pending. Deepen interactive and historical analysis, branching, comparison and robustness. | [API operations](research-execution-modernization.md#workstation-operations), [research evidence](../strategy-builder-research-evidence.md) |
| Phases 7–10 | Pending. Executable preparation, paper, live and portfolio evaluation need separate designs and validation. | [Execution boundary](../../ai/context/README.md#execution-boundary-context), [strategy dictionary](../../domain/strategy-order-execution.md) |

## Persistence, upgrade and rollback

No schema migration, account changes or historical backfill are required. Upgrade all hosts
that share a data root together. An older host holding the study lease cannot process project
jobs. Back up the whole data root consistently before a restore. The new version 1 files live
under `{dataRoot}/strategies/research-projects/{scopeKey}/`. The key is the same tenant and
company hash used by saved definitions. Records verify their scope and path on read. File
envelopes contain a version and SHA-256 digest over the stored payload bytes. The digest
detects accidental corruption and does not authenticate an administrator who can rewrite files.

| Relative path | Purpose |
| --- | --- |
| `projects/{projectId}/{revision}.json` | Immutable revision, zero-padded to ten digits. The highest committed revision is current. |
| `experiments/{projectId}/{experimentId}.json` | Immutable snapshot. Its stored digest binds the submission fingerprint even after a future reader adds optional fields. |
| `active/{attemptId}.json` | Queued or running receipt. Contains the original scope for background work and any reserved evidence or check ID. |
| `results/{attemptId}.json` | One committed result with its final receipt. The result ID is inside the payload. The maximum size is 8 MiB. |
| `history/{projectId}/{experimentId}/{ticks}-{attemptId}.ref` | Empty chronological index entry for all states. Names are checked against receipts. |
| `attempts/{attemptId}.json` | Compact terminal receipt for all outcomes. The scope-wide key prevents reuse on a different experiment. |

Project mutations hold a cross-process scope lease. The existing study worker holds the single
writer lease for jobs. It runs one job per data root and admits at most five outstanding jobs
per company across both kinds. Fifty finished walk-forward studies remain the existing study
limit. Project results persist independently. Archive preserves them and does not delete files.

The worker indexes queued attempts after storing their active receipt. Recovery and completion
repair a missing index entry. On completion the worker commits a successful result before
the terminal receipt, then removes the active receipt. Readers can recover the outcome from the result
during handoff. At restart the worker resumes queued jobs, finalizes committed results and
marks unfinished running jobs interrupted or cancelled. It can recover a retained evidence
or check link by its exact reservation. A Builder check alone cannot recover the comparison of
observed inputs. An interrupted attempt receives no fabricated metrics, agreement or end time.
Damaged jobs stay on disk for inspection. Stop the worker before restoring files.
Preserve the original data, artifact registry, Builder evidence and membership index, working
sets and strategy run repository together. Do not reset a submission by deleting a receipt.

Rolling the application back leaves the new directory in place. Older clients still read
definitions, evidence, promotion records and execution artifacts through their existing
contracts. Only an explicit historical reference creates an experiment for older evidence.
Unknown runtime details stay null. Importing a record after a later definition edit uses
the revision retained in that record. No experiment changes the definition's history.

## Limits and operational risks

- This is a local filesystem store using the existing Builder data root. It depends on reliable
  file locks and atomic renames. It has no independent distributed queue or automatic pruning.
  Monitor space for results, artifacts and revisions. Paging limits response size, and offset
  pages can move while other users write.
- Sealed working sets are host-managed. Scope protects project files and evidence. It does
  not turn a host's market partitions into company-owned market data. Seals establish file
  integrity within their verified range, not usage rights or complete trading coverage.
- For an ordinary attempt, unsealed market files can change or be removed. Explicitly retained
  Builder evidence keeps its existing market-data retention controls. Keep the sealed input
  files for repeatable work. Imported dividend payments are captured when configuring a new
  experiment. Mutable reference terms and later corrections can still affect outcomes.
- Data quality findings, observed coverage and time cutoffs describe a particular replay.
  Older evidence cannot establish unrecorded inputs. Only project attempts capture a digest
  of the replayed bars. It can reveal a change, but cannot restore the original files.
- Results keep the Builder summary, baseline, attribution, trade statistics, outcome fingerprint,
  warnings and available input diagnostics. Equity and the fills listed by Builder contribute
  to the fingerprint. Fills beyond Builder's listing limit contribute only to the count.
  The full execution journal, individual fills and daily chart series are not archived, even
  if the original request asked the engine to calculate a daily series. A future interactive
  view needs a separate detail retention policy or an explicitly identified new replay.
- A configured branch can override declared numeric parameters. The research artifact
  identifies the saved source, and the configuration records effective values. Save a new
  definition revision to retain changed parameters as evidence. A historical configuration
  only supports reproduction. Start a fresh child on a saved revision to change the inputs.
- Existing strategy publication, promotion, authorization, risk, reconciliation and order
  handling remain independent. The later lifecycle fixtures exercise offline representations.
  No broker, real order, promotion approval or deployment is part of this work.

## Phase 2 workspace

Enter through **Strategy → Strategy library** or the command palette. The existing Strategy
overview, Builder, Designer, Quant Lab, promotions, histories and trading routes remain
available. The library combines scoped Builder definitions, linked projects, experiments,
Designer drafts, engine definitions and up to 500 recent runs. Detail reads are bounded.
Missing sources appear as partial coverage. Asset classes, tags, archive flags and runtime
facts can only be shown where the corresponding read model supplies them. A project can
still name a deleted definition with readable evidence. The library keeps the last completed
backtest available when a later attempt fails. Its review link opens the failed attempt.
A matching result supplies the observed data time. A requested cutoff or dataset verification
time alone leaves freshness unknown.

The workspace keys selection by source, strategy ID and revision. A revision switch clears
dependent evidence, experiment, attempt, comparison, time and instrument selections.
A saved experiment selects its own definition revision, project snapshot and inputs.
The project editor preserves the expected revision, links and existing baseline. On
conflict, retain the operator's draft while they inspect the new version. The operator's shell
keeps unsaved project text, experiment inputs and unresolved submission IDs in memory
during tool visits. Changing the operator or fund account clears them. Save edits before
reloading. Check attempt history on a fresh session before resubmitting a job. Rule recovery
uses Builder's existing draft mechanism for the same base revision.

**Run experiment** stores an attempt and its result. **Run and record evidence** requests
a new backtest and a separate Builder history record. The host checks the saved revision,
parameters and benchmark restriction. Builder review still refers to that history.
**Check reproduction** replays the selected original attempt. Keep the reported outcome,
data coverage, bias warnings and unknown values intact. A participation rate of zero
removes the participation cap.

| URL state | Meaning |
| --- | --- |
| `source`, `strategyId`, `revision`, `workspace` | One authoring source, definition, document, registry version or retained run revision and its active section |
| `projectId`, `experimentId`, `attemptId`, `evidenceId` | Scoped research records, checked against their parent IDs |
| `dataset`, `researchFrom`, `researchTo`, `benchmark` | Portable interactive inputs. Research dates do not change the shell's operating period |
| `instrument`, `timestamp`, `inspector` | Instrument and recorded evidence time, plus metadata or findings |
| `selectedRun`, `compare` | A retained run and comparison, checked against scoped history |

The shell injects the native Builder and run panels. Designer opens the exact draft in its
own editor. Quant Lab stays an independent script tool. A registry entry describes declared
modes. Only a retained run can open its existing deployment or monitoring panels. The history
status alone cannot prove current engine activity. No command palette action submits a job,
approves promotion, starts a deployment or places an order.

## Phase 3 handoff

1. Build on the [workspace validation](research-execution-validation.md#phase-2-browser-workspace).
   Confirm the exact PR head checks and the next product scope first.
2. Keep interactive equity, drawdown, fills and journal displays tied to the native response.
   Saved summaries expose fewer details. Add a storage contract before promising full
   historical chart or trade replay.
3. Preserve the experiment's frozen assumptions and hypothesis. Resolve the selected
   receipt and committed result separately. Continue reusing the submission UUID after
   an uncertain response and preserve unknown progress, failure and unavailable replay.
4. Keep source and output evidence separate. Builder and its publications remain research-only.
   Leave eligibility, authority and runtime decisions with the existing services.
