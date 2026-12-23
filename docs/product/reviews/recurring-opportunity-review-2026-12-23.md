# Recurring Opportunity Review (2026-12-23)

**Status:** prioritization input; not a governance decision and not a roadmap-status document
**Owner:** core-team
**Reviewed:** 2026-12-23
**Baseline:** `origin/main` at `64c96ceb4` (#4604)

> This document ranks opportunities. It does not move a roadmap row or certify a release. The
> roadmap registry (`docs/roadmap/README.md`, `docs/roadmap/data/*.yml`) stays authoritative.
> All findings come from reading the code. No builds or tests were run for this review.

## Prior recommendations and their state

The previous review in this series is the
[Recurring Opportunity Review (2026-12-03)](recurring-opportunity-review-2026-12-03.md) and its
same-day addendum. Its working plan is
[`platform-review-follow-ups-2026-12.md`](../../engineering/plans/platform-review-follow-ups-2026-12.md).
Dated domain reviews from 2026-12-05 to 2026-12-22 also covered financial connectivity, investment
discovery, Strategy and OMS governance, holdings scenarios, feature completeness, bond screening,
documentation and open-source acquisition. This pass does not repeat those topics.

| Item (2026-12-03) | State on 2026-12-23 | Treatment here |
| --- | --- | --- |
| R1 One governed-action record | **Not started.** `AuditTrailExplorerService` still reads three sources (`src/Meridian.Ui.Shared/Services/AuditTrailExplorerService.cs:18-20`). No shared projection contract exists. **Importance has grown** (see below). | Repeated, with new evidence |
| R2 No-op WPF "Repair gaps" | **Done** in #3922 | Closed |
| R3 Reporting lifecycle axes in the shared seam | **Unchanged in code.** New detail: `buildChangeSinceReview` (`src/Meridian.Ui/dashboard/src/lib/report-change-since-review.ts:183`) is called only from its own test. No component imports it. | Reconsidered (see below) |
| R4 Archive deduplication | **Unchanged.** `ScheduledMaintenanceService.cs:532-536` still reports "no server-side implementation". | Still open; nothing new, not repeated |
| R5 Read-only MCP domain tools | **Done** in #3992 | Closed |
| N1 Cash ladder never sees holdings | **Unchanged.** `PortfolioCashLadderReadService.cs:86-94` still rejects account scope, and no `IPortfolioHoldingsSource` is registered. | Still open; nothing new, not repeated |
| Decide on `FundWorkflowCommandHandler` (keep or remove) | **Still open.** The handler is registered (`CommandServiceRegistration.cs:67`) and only tests call it. `PRD-200` is still open. | Not repeated |

### R1: why it is repeated

The 2026-12-03 case was timing: in-flight work was about to add more decision stores. That has
happened. Since the `9110e65f` baseline, about 850 C# files were added. Among them are at least
five new persisted records that carry a reviewer, a rationale or an approval:

- `JsonlStrategyRunReviewStore`
- `JsonlInvestmentThesisStore`
- `StrategyDeploymentDraftService`
- `StrategyBuilderEvidenceService`
- `FundUnitRegisterService`

None of them reaches the cross-store explorer. Slice 1 of the plan (the contract, plus adapters for
the three stores the explorer already reads) is still the cheapest point to stop the spread. Each
new store adds one more adapter to write later. The proposal itself is unchanged.

### R3: reconsidered

The case for moving the four lifecycle axes into C# assumed the browser relies on them. Half of
that logic is not used at all: the change-since-review builder has no caller in any component.
Before anyone ports it for WPF parity, decide whether to wire it in the browser or delete it.
The status projection in plan section 2 stays worth doing. Porting the unused builder does not.

## Where this pass spent its attention

The 2026-12-03 pass covered Risk, Audit (partly), Workflow (partly), Mcp, DataIntegration and
archive integrity. Since then most commits have gone to FinancialOperations, Instruments,
Execution, Ui.Services, Core, QuantScript and Risk. This pass looked at projects with one to five
commits in the last 30 days, and at how they connect to the active lanes:

- Identity, Platform, ProcessIsolation, LifecycleSupervisor
- QuantScript and its worker
- Optimization, Backtesting.Sdk, and the walk-forward and promotion path
- Reporting, Reporting.ReadModels, Documents
- Connectivity.Fix
- Workflow (environment designer and runbooks)
- Audit (the compliance log)

## Recommendations

### A1: The live-promotion gate accepts walk-forward figures nobody can trace, and ignores how many variants were tried (new, highest value)

**Evidence.**

- `POST /api/promotion/runs/{runId}/walk-forward-evidence`
  (`src/Meridian.Ui.Shared/Endpoints/PromotionEndpoints.cs:225-266`) builds
  `StrategyRunWalkForwardEvidence` directly from the request body: out-of-sample Sharpe, drawdown,
  degradation ratio and window count.
  - A code comment says the evidence "must point at the retained walk-forward report … so a
    reviewer can trace the figures instead of trusting typed numbers".
  - The only check is that `SourceReference` is not blank. Nothing resolves it. The only other
    mention is its doc comment (`src/Meridian.Strategies/Models/StrategyRunEntry.cs:22`).
- `StrategyRunEntry.Validate()` checks only that the values are finite and non-negative.
  `PromotionPolicy.fs` has no input for trial count, deflated Sharpe or probability of overfitting.
- The strategy builder already computes all three. It keeps a durable trial ledger
  (`StrategyBuilderTrialLedger.cs`), and readiness reports "best of N variants" with a deflated
  Sharpe (`StrategyBuilderEvidenceService.cs:617-660`). Nothing in `Meridian.Strategies` reads that
  readiness.
- `IWalkForwardService` is registered only in `src/Meridian.Wpf/Features/Strategy/StrategyFeatureModule.cs:68-72`.
  Nothing resolves it. A `WalkForwardReport` therefore has no path to the promotion gate.
- `BatchBacktestService.ApplyParameters` (`src/Meridian.Backtesting/BatchBacktestService.cs:302-325`)
  accepts cost and realism settings as grid dimensions. These include slippage, commission, market
  impact, `FillTiming` (including `SameBar`) and `DelistingPolicy`. `WalkForwardService` picks the
  best training run by objective and carries those settings into the out-of-sample run. A grid
  that includes them selects the cheapest costs or same-bar fills as the "best parameters".
  The `SameBar` bias warning from each test run is not carried into `WalkForwardReport.Disclosures`.

**Why it outranks the rest.** This is the gate that can authorize live trading. The repository has
put real work into keeping research honest: trial ledgers, deflated Sharpe, PBO and next-bar
fills by default. At the last step, though, the gate trusts typed numbers and drops the trial
count. Fixing it means connecting parts that already exist.

**Proposal.**

1. Have `SourceReference` resolve to a retained strategy-builder evidence id, or a stored
   walk-forward report, in the same tenant scope. Derive the figures on the server from that record
   and stop taking them from the request body. **Effort:** M.
2. Add `TrialCount` and `DeflatedSharpe` to `StrategyRunWalkForwardEvidence` and
   `PromotionPolicyInput`, with a threshold rule in `PromotionPolicy.fs`. **Effort:** S once step 1
   lands.
3. Refuse cost and realism keys in `WalkForwardRequest.ParameterGrid` (hold them constant), and
   merge test-run `BiasDisclosure` warnings into the report. **Effort:** S.
4. Wire `IWalkForwardService` to a surface that records linked evidence, or remove the
   registration. **Effort:** S to remove, M to wire.

**Roadmap fit:** `W13-STRAT-001`. **Overlap:** open #4610 changes strategy-run scope and lookup
in `Meridian.Strategies`. Build on it or coordinate before editing `PromotionService`.

### A2: Four places report success or assurance for work that never happens (new; the same defect class as the 2026-12-03 R2)

Each of these is small. They are grouped because they share a fix pattern: be honest first, then
build it.

| Finding | Evidence | Operator impact | Honest-first fix (S) |
| --- | --- | --- | --- |
| Fund-operations persistence cutover is a no-op | `StorageFeatureRegistration.cs:854-875` parses `FundOperationsPersistence.DomainModes` into `FundOperationsPersistenceOptions`, which nothing resolves. `DomainReadSwitch` and `FileShadowProjectionWriter` have no callers outside `Meridian.Platform`. Five `NoOpDomainProjectionReconciliationJob`s (which always return `[]`) run every 5 minutes through `ProjectionReconciliationHostedService`. | Setting `ReadMode: PersistedProjection` changes nothing, and a clean "no discrepancies" log is recorded for fund structure, accounts, direct lending, banking and money-market data | Log an error or refuse to start when a non-default domain mode is set. Remove the no-op jobs and the hosted service until real ones exist |
| Runbook dry run passes runbooks that cannot run | No production `IRunbookStepHandler` exists; the only ones are test fakes. Every real `--runbook-run` ends `Blocked`. The dry run (`src/Meridian.Workflow/Runbooks/RunbookExecutor.cs:60-113`) never checks for a handler and returns `Succeeded`. `docs/reference/cli-reference.md:167,188` describes the feature as working. | A green preview is followed by a run that always blocks | Make the dry run report step kinds with no handler as Blocked. Mark runbooks as preview in the CLI help and docs |
| `ReviewCorporateActionTax` can be granted but is never checked | Defined at `UserPermission.cs:142-143` and assignable through role profiles. Nothing outside `Meridian.Identity` references it. The projection that reads `ApprovedTaxClassification` (`CorporateActionAccountingProjectionService`) is registered, but only tests resolve it. | An operator can grant "tax review" believing it separates duties. It controls nothing | Mark the permission "not yet enforced" in the role UI, or stop it being assignable |
| Environment designer can lose published versions without an error | `EnvironmentDesignerService.LoadState` (`src/Meridian.Workflow/EnvironmentDesign/EnvironmentDesignerService.cs:1392-1397`) swallows `IOException` and `JsonException` with no log. The next save then atomically overwrites the unreadable file with empty state. Changes are applied in memory before they are written, and are not rolled back if the write fails. | Published organization, fund and ledger environment versions and their rollback history disappear without an error | Fail closed or quarantine the file, as `FileComplianceApprovalStore` does (`ComplianceApprovalStore.cs:237-242`), and add a test with a corrupt file. Fixing write ordering is M |

**Why now.** Phase 0, "honest data-plane basics", set the bar that a confirmed action must not
report work it did not do. These four were outside the surfaces that phase examined.

### A3: An engine fault stops FIX drop-copy until the process restarts, and no screen shows it (new)

- After a journal write fails, `FixDropCopyEngine` sets `_fault` and never clears it. Every later
  inbound message throws, and so does `FixDropCopyActivitySource.GetActivitySnapshotAsync`
  (`FixDropCopyActivitySource.cs:69-70`).
- `FixDropCopySession` has no reset. Once the initiator exists, `Start()` does nothing.
- The only status surface is the loopback-only `GET /api/connectivity/fix-drop-copy/status`
  (`src/Meridian/UiServer.cs:773-784`). No browser, WPF or other code reads it.
- The journal is never rotated. `ReadAll` loads the whole file on every start
  (`FixDropCopyJournal.cs:48`).

The parts that matter most are sound: the journal is fsynced before the sequence number moves on,
replay fails closed, and sending is refused. The gap is what the operator can see and do.

**Proposal.**

- Show the drop-copy status on the Data or Settings connectivity view. **Effort:** S–M.
- Add a "clear fault and restart session" action that checks the journal again first.
  **Effort:** M.
- Split the journal by day and stream it on replay. **Effort:** M.

### A4: The compliance audit log rewrites the whole file for every event (new)

`ImmutableAuditLogService.Persist` (`src/Meridian.Audit/Compliance/ComplianceServices.cs:225-249`)
calls `AtomicFileWriter.AppendLinesAsync(...).GetAwaiter().GetResult()` while holding a lock.
`AtomicFileWriter`'s append copies the existing file to a temp file, then fsyncs and renames it
(`src/Meridian.Storage/Archival/AtomicFileWriter.cs:351-408`). Every
`POST /api/compliance/actions/evaluate` therefore does work proportional to the whole log, blocks
synchronously and runs one at a time. The 2026-12-10 runtime review covered this pattern only for
`AuditChainService`.

**Proposal.** Use a true append that fsyncs each line and handles a torn final line, as
`FixDropCopyJournal` already does, or write daily segments. Make the call async. Inject
`TimeProvider`. **Effort:** M.

### Smaller findings (not recommended on their own)

- **Strategy builder.**
  - Readiness compares the selected parameters across the sweep and walk-forward. It does not
    check that they used the backtest's cost, window and bar-source assumptions
    (`StrategyBuilderEvidenceService.cs:534-686`).
  - A walk-forward with no parameter ranges re-tests fixed parameters and can still pass as out of
    sample.
  - Builder backtests always use `DelistingPolicy.Hold` (`StrategyBuilderBacktestService.cs:143`)
    and drop the engine's `BiasDisclosure` warnings.
  - Walk-forward training runs are not written to the trial ledger.
  - These belong with A1.
- **WPF RunMat.** It starts scripts through `WorkerProcessLauncher` rather than `ContainedProcess`
  (`RunMatService.cs:231-243`). That means no Job Object, no timeout and unlimited captured output.
  If the app is killed, the child process keeps running. **Effort:** S.
- **QuantScript in the hosted app.**
  - With default settings the Linux cgroup quota is 0.2 of a core
    (`LinuxWorkerSandbox.cs:167-168`: 60 s of CPU over a 300 s timeout).
  - A new worker per request means `MaxCachedCompilations` cannot help.
  - Runs that do real work reach the wall-clock timeout before the CPU budget.
  - Sandboxing itself checked out well: bubblewrap, no network, cgroup limits, fail-closed setup.
- **LifecycleSupervisor pipe.**
  - It accepts `register-host` and `host-status` from any client running as the same user, with no
    check of the client's process id.
  - It puts the reported session id into a receipt path without validating it
    (`LifecycleSupervisorRuntime.cs:747-752`).
  - The risk is low because only the same user can connect, but startup and shutdown receipts can
    be spoofed.
- **Report packs.** `ReportGenerationService` stamps `Guid.NewGuid()` and the wall clock
  (`ReportGenerationService.cs:74-79`). Two generations from the same frozen journal boundary
  cannot be matched. This contradicts the injected-clock direction from #4248.

## Examined and found healthy

- **Endpoint authorization.** A scan for mutating routes found none without a permission
  requirement or explicit declaration. Login sessions re-resolve permissions on every request.
  Passwords use PBKDF2 with 210k iterations.
- **QuantScript web isolation.** Workers run in their own process under bubblewrap and a cgroup,
  and fail closed when either cannot be set up. `TrustedLocalExecution` is refused on the web path.
  Production builds refuse Quant Lab.
- **FIX drop-copy session safety.** Persisted messages, no reset on logon, idempotent ExecID
  admission, sends refused, torn-tail truncation.
- **Backtest look-ahead controls.** Next-bar fills by default, enforced in `BacktestEngine`.
  Corporate-action adjustment anchored to the request end date. Universe-source disclosure.
  Overlapping walk-forward windows rejected.
- **Documents and Reporting.ReadModels.** Rendering is deterministic, quota records are written
  atomically, and every read-model type has a production consumer.

## What is genuinely new in this review

- **New:**
  - A1: the promotion gate's unverified walk-forward evidence and missing trial count, cost keys
    in walk-forward grids, and the unwired `IWalkForwardService`.
  - A2: four false-assurance findings (fund-operations persistence, runbook dry run, the unenforced
    tax-review permission, environment-designer data loss).
  - A3: FIX drop-copy fault recovery and visibility.
  - A4: the compliance audit log's full-file rewrite on every event.
  - The smaller findings above.
- **Existing item, new evidence:** R1. At least five new rationale-bearing stores have been added
  since 2026-12-03, and slice 1 has not started. It still outranks everything here except A1.
- **Reconsidered:** R3. The browser's change-since-review builder is unused, so porting it for WPF
  parity would copy dead code. Decide whether to wire it or delete it first.
- **Status changes:** R2 and R5 are done. R4, N1 and the `FundWorkflowCommandHandler` decision
  have not moved and are not argued again.
- **Unchanged and not repeated:** the reporting status projection (plan section 2), archive
  deduplication, and cash-ladder account scope.
