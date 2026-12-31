# Research and execution implementation progress

- **Status** — Phase 1 implemented and feature tests passed. Phase 2 awaits product scope and review.
- **Owner** — Strategy Analytics
- **Reviewed** — 2026-12-31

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
Check the hosted quality and integration results on the PR head before starting Phase 2.

## Handoff

| Scope | Current state | Code to open first |
| --- | --- | --- |
| Phase 1 projects | Scope-owned, revisioned projects with editable hypothesis, tags, linked definitions and baseline. CAS protects edits and archive. | [Service](../../../src/Meridian.Backtesting/StrategyBuilder/ResearchProjectService.cs), [store](../../../src/Meridian.Backtesting/StrategyBuilder/ResearchProjectStore.cs) |
| Phase 1 experiments | Scoped immutable inputs, explicit parent, saved revision and parameters. Optional historical source by evidence ID. | [Models](../../../src/Meridian.Backtesting/StrategyBuilder/ResearchModels.cs), [artifact registry](../../../src/Meridian.Strategies/Artifacts/StrategyArtifactRegistry.cs) |
| Phase 1 attempts | Native backtest, explicit record and reproduction in the same worker as walk-forward studies. Separate successful result and terminal receipt. | [Worker](../../../src/Meridian.Backtesting/StrategyBuilder/StrategyBuilderStudyRunService.Research.cs), [operations](../../../src/Meridian.Backtesting/StrategyBuilder/ResearchProjectService.Attempts.cs), [persistence](../../../src/Meridian.Backtesting/StrategyBuilder/ResearchProjectStore.Attempts.cs) |
| Phase 1 lineage | Exact evidence, check, artifact and scoped strategy history lookups. Distinct reproduction source links. No execution link is inferred. | [Lineage](../../../src/Meridian.Backtesting/StrategyBuilder/ResearchProjectService.Lineage.cs), [publisher](../../../src/Meridian.Backtesting/StrategyBuilder/StrategyBuilderRunPublisher.cs) |
| Phase 1 client | Source-generated Builder JSON, shared workstation endpoints, generated route literals and typed HTTP functions. | [Routes](../../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ResearchProjects.cs), [browser API](../../../src/Meridian.Ui/dashboard/src/lib/api/research-projects.api.ts) |
| Phases 2–6 | Pending. Start with project selection and hypothesis editing. Reuse existing Builder studies before adding new analysis. | [API operations](research-execution-modernization.md#workstation-operations), [research evidence](../strategy-builder-research-evidence.md) |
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

## Next session

The backend and typed client are ready for Phase 2 project selection and hypothesis editing.
Check the final PR results before building on this branch. Phases 2–10 remain open. None of
these checks establish eligibility for paper or live trading.

1. Check the validation log and hosted PR head, then confirm the Phase 2 product scope.
2. Use the scoped project clients. Preserve typed conflicts and never silently replace a
   changed baseline. Keep archived records accessible for inspection.
3. Generate one submission UUID per intent. On connection loss reuse it and poll the existing
   receipt. Show explicit failure, unavailable replay and unknown progress states.
4. Keep source and output links separate in any history view. Display missing later stages
   as unavailable. Retain the research-only restrictions through every subsequent phase.
