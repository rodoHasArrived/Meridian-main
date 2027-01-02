# Research and execution modernization

- **Status** — Active working plan
- **Owner** — Strategy Analytics
- **Reviewed** — 2027-01-01

Start with [progress](research-execution-progress.md) and [validation](research-execution-validation.md).
The [strategy dictionary](../../domain/strategy-order-execution.md) defines the records.
The [roadmap registry](../../roadmap/README.md) owns delivery status.

## Ten phases

Phase 1 established the research contracts. Phase 2 adds the strategy library and browser
workspace described in the [handoff](research-execution-progress.md#phase-2-workspace).
The grouping of phases 3–10 remains a working sequence. Confirm each phase's scope before implementation.

| Phase | Outcome | Dependency or decision |
| --- | --- | --- |
| 1 | Durable projects, configurations, attempts, results and lineage | Reuse scoped Builder data, sealed inputs, history and the bounded study worker. Keep execution closed. |
| 2 | Find a strategy and follow a revision from hypothesis to evidence and preparation | Preserve authoring identities, project ownership, revision conflicts, archive semantics and research-only restrictions. |
| 3 | Run and inspect historical and interactive research | Show actual inputs, data limitations, progress and failures. |
| 4 | Branch experiments and select a baseline | Preserve parent identities and show effective parameter and dataset differences. |
| 5 | Compare strategies and results | Establish which metrics, calendars, costs and windows are comparable. |
| 6 | Assess robustness | Connect walk-forward, sensitivity, trial counts and independent evidence to exact revisions. |
| 7 | Prepare an executable strategy | Define a separately reviewed conversion and parity contract. Unsupported constructs must stay research-only. |
| 8 | Rehearse on paper | Require an eligible executable artifact and the existing promotion, account and risk controls. |
| 9 | Authorize and monitor live execution | Require independent operator authorization, expiry, recovery, reconciliation and stop controls. |
| 10 | Study portfolio-level effects | Preserve allocation, cross-strategy exposure, costs and attribution across comparable runs. |

## Baseline investigation

The starting point is `bfbfa048ed640335c9fbdf8c46f39c33f5974863` on `origin/main`.
The earlier review at `53452b6c9fea7b8cac7abbf429024d3c2ef80a1b` still applies.
Integration with `0c3d162ec9b9ec6ed405cb3677e9b4e9f9accac3` added the upstream account
profile route and type export beside the research entries. The Builder, promotion and
live authorization boundaries remained unchanged.

* The [Builder](../../../src/Meridian.Backtesting/StrategyBuilder/) has scoped saved definitions,
  immutable [research evidence](../strategy-builder-research-evidence.md), a trial ledger, kept
  sweep experiments, a native replay engine and background walk-forward jobs. A sweep names
  one grid. It cannot serve as the project, configuration and history of all attempts.
* [Working sets](../../operators/research-working-sets.md) identify sealed market partitions
  in a host data root. Coverage, file integrity, remaining mutable inputs and agreement on
  reproduction are separate observations.
* `StrategyBuilderRunPublisher` verifies the retained record by replay before adding a
  research-only summary to `IStrategyRepository`. The artifact registry stores the exact
  scoped definition as `ComposedResearch`. A matching label or nearby time proves nothing.
* `StrategyRunEntry.IsResearchOnly`, `PromotionService`, `StrategyDeploymentDraftService`,
  `StrategyLiveAuthorizationService` and `LiveTradingEngine` enforce that boundary.
  The [Designer](../../architecture/strategy-builder-integration.md) has a different supported
  grammar and revision binding. Neither its executable artifact nor a paper or live deployment
  follows from Builder evidence. Existing promotion records, activation state, the execution
  gateway and risk reservations remain under their existing owners.
* The workstation uses the shared Strategy endpoint group, `UiApiRoutes`, source-generated
  Builder JSON and the dashboard HTTP client. There is no new execution route, browser
  workspace, desktop surface, or second strategy repository in this phase.

## Phase 1 contract

Use [ResearchModels.cs](../../../src/Meridian.Backtesting/StrategyBuilder/ResearchModels.cs) for
the wire records and [ResearchProjectService](../../../src/Meridian.Backtesting/StrategyBuilder/ResearchProjectService.cs)
for the invariants. The server gets company, tenant and actor from the workstation session.
Members with `ViewStrategies` or `ManageStrategies` can read within that scope. Writes require
`ManageStrategies`, an authenticated actor and the workstation mutation rate limit. The creator
owns the project. Other managers in the same scope can edit it and leave their own identity
on the new revision.

| Record | Durable identity and meaning | What may change |
| --- | --- | --- |
| Project | Server ID, scope, owner, hypothesis, tags, definition links and optional baseline | Each full update or archive appends a numbered revision. The previous revision and actor remain available on disk. |
| Experiment | Server ID under one project revision, optional parent, exact definition ID and revision, effective parameters and inputs | Immutable. Branch with another create operation. A project edit does not reconfigure earlier experiments. |
| Submission | Caller UUID within a tenant and company. The fingerprint binds the saved configuration bytes, operation, source and retry reference. | Transport retries reuse the same submission. Different intent with the same UUID conflicts. |
| Attempt | An ID derived from scope and submission, with its own state, actor, timestamps and optional source attempt | Only a queued or running attempt can change. Unknown progress is null. An interrupted job has a discovery time, no invented finish time. |
| Historical result | Server result ID with a one-to-one attempt link, observed coverage, metrics, warnings, provenance and differences | Written once. No result exists for a failed backtest. A divergent comparison can complete successfully and have its own result. |
| Evidence and check | Existing Builder records and IDs | Explicit retention or an explicit check appends through the existing service. Neither edits the original. |
| Strategy history | Exact published Builder run ID, verified against its scope, revision, artifact, evidence, settings, dataset and outcome | Only the existing publish workflow creates this link. A replay can point to its source publication without claiming a new one. |
| Execution | Separate executable artifact, paper and live deployment IDs | Null until an authoritative relationship exists. A research publication grants no trading authority. |

### Workstation operations

The [endpoint group](../../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ResearchProjects.cs)
is rooted at `/api/workstation/strategy/builder/research-projects`. In the table, `P` is
`/{projectId}`, `E` is `P/experiments/{experimentId}` and `A` is `E/attempts/{attemptId}`.
All lists take `offset` and `limit` (default 25, maximum 100) and return `items`, `offset` and
`nextOffset`. A null next offset ends the list. Reload from the beginning after concurrent writes.

| Method and suffix | Input and result |
| --- | --- |
| GET root, GET P | List active projects, optionally `includeArchived=true`, or read one project. Pass `revision` to read the exact hypothesis an experiment referenced. |
| POST root | `ResearchProjectInput` creates a project at revision 1. Returns 201. |
| PUT P, POST P/archive | Supply `expectedRevision`. An update replaces the editable fields in `project`. Omitting `baselineExperimentId` clears it. Archive preserves reads and in-flight jobs and blocks new work. |
| GET P/experiments, GET E | List configurations or read one snapshot. |
| POST P/experiments | Supply `expectedProjectRevision`, linked `definitionId`, exact `definitionRevision`, and either `assumptions` or `sourceEvidenceId`. Optional `parentExperimentId` must belong to P. Returns 201. |
| GET E/attempts, GET A | List compact receipts or poll one. Progress is local to the worker and has no estimated percentage. |
| POST E/attempts | Supply `submissionId` and `kind` with any required source. Returns 202 and the current receipt, also on duplicate submission. |
| POST A/cancel, GET A/result | Request cancellation or read an immutable successful result. A commit that won the cancellation race remains authoritative. |
| GET E/lineage | Omit `attemptId` for the configuration alone. Supply an exact attempt to include its result, source and downstream links. No implicit latest attempt. |

The [dashboard client](../../../src/Meridian.Ui/dashboard/src/lib/api/research-projects.api.ts)
uses [typed records](../../../src/Meridian.Ui/dashboard/src/types/research-projects.types.ts) and
routes generated from [UiApiRoutes](../../../src/Meridian.Contracts/Api/UiApiRoutes.cs).
Pass an abort signal to stop an HTTP request. Cancel a durable attempt separately. Read failures
are never substituted with development fixtures. `researchError` identifies domain errors in an
`ApiError`. Authentication, permission and rate-limit failures retain the host's error format.

| Failure | Client action |
| --- | --- |
| 400 invalid request, 413 request too large | Correct the fields. Research requests and stored metadata are bounded to 512 KiB. |
| 404 missing reference | Reopen the project and select an accessible record. Foreign records have the same response. |
| 409 revision or submission conflict | Refresh before updating. Resolve changed inputs explicitly. A new evaluation needs a new UUID. |
| 409 archived, queue full, result unavailable | Respect the archive, wait for capacity or read the attempt's actual state. |
| 500 integrity failure | Preserve the files for diagnosis. Never show a substitute result. |
| 501 absent service, 503 unavailable worker or storage | Check host composition, worker ownership and disk access. After uncertain transport, resend the same submission. |

### Reproduction and execution policy

* `Backtest` runs the captured research definition and effective parameters through the native
  engine. It uses the existing trial-counting path where the saved definition allows it.
* `RecordBacktest` explicitly requests evidence for the currently saved revision. Save any
  changed parameter as a definition revision first. The existing evidence format omits
  benchmarks, so benchmark experiments can run but cannot be retained through this command.
* `Reproduce` takes a successful original `sourceAttemptId`, or uses a historical configuration's
  exact retained backtest. The latter does not acquire a fictional earlier attempt. Existing
  evidence checks compare recorded figures, equity and listed fills. Local attempts also compare
  observed rows, sources, data revisions, calendars, session coverage, evaluated security
  terms, engine revision and benchmark.
  A streaming digest binds each replayed bar to its effective symbol, provider, time and role
  in the strategy, warm-up or benchmark. An unversioned volume correction can therefore diverge
  even with identical trades and profit. Historical evidence can verify only what it kept.
* A deliberate retry after failure, interruption or cancellation names `retryOfAttemptId` on a
  fresh submission with the same kind and source. No automatic retry of interrupted execution.
* The configured dataset, actual result and current verification answer different questions.
  A seal verifies selected market partitions, including an outside benchmark. Coverage gaps
  are explicit. A mutable replay may agree today and diverge tomorrow. A seal does not freeze
  security terms, corporate actions or all economic inputs. Original and current findings stay
  separate even if a referenced file disappears.
* For new configurations `currency` denotes the native USD account convention and `calendar`
  names the engine's schedule resolver. `priceBasis` records the requested treatment
  (`AsStored` or `Adjusted`). Results keep the observed bar declarations per symbol, including
  `Unknown`, and the available per-instrument calendar and missing sessions. Do not read
  `AsStored` as proof of raw prices or assume every symbol used the same calendar.

See [progress and operations](research-execution-progress.md) for storage, migration, risks
and the next phase, and [validation](research-execution-validation.md) for executable proof.
