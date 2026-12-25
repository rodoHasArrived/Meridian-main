# Platform Review Follow-ups (2026-12-03)

**Status:** draft
**Owner:** core-team
**Reviewed:** 2026-12-03

Working plan for three findings from the 2026-12-03 platform review. A fourth finding, the
desktop "Repair gaps" button whose endpoint answered "queued" without doing work, was fixed in
the same change that added this plan: `POST /api/analytics/gaps/repair` now runs a real backfill
through the shared backfill coordinator. This plan is a working input, not a status source; live
status stays in the [roadmap registry](../../roadmap/README.md).

## 1. One shared record for decisions and approvals

**Problem.** The review counted at least 15 separate audit, approval and attestation stores. The
only cross-store search screen reads 3 of them. The maker-checker and review-step work (#3912)
keeps its own rationale. Strategy Designer decision records (#3915,
`src/Meridian.Strategies/Live/Designer/DesignerDecisionRecorder.cs`) are held only in memory, up
to `MaxRecords = 10_000` per run, and nothing reads them yet. Three pieces of in-flight work would
each add another store: the next decision-record slice, the #3918 risk-decision log, and the next
review-step phase.

**Direction.** Add a shared read contract (working name `DecisionRecord`: id, kind, subject,
actor, decision, rationale, evidence links, occurred-at, source store, source id) and a projection
interface that each existing store implements to *read its records into* the shared shape. Do not
migrate existing stores. New work writes to its own store as today and adds a projection, or writes
to the shared store once one exists.

**Slices.**

1. Contract and projection interface in `Meridian.Contracts`; adapt the three stores the search
   screen already reads, with no behaviour change.
2. Route the in-flight work through it before it merges: Designer decision records (add a durable
   sink behind the in-memory recorder), the #3918 risk-decision log, and the review-step rationale.
3. Point the cross-store search screen at the projection and add the remaining stores one at a
   time, each with a projection test.

**Decided 2026-12-24: removed.** `FundWorkflowCommandHandler` was a third approval model that was
registered but called only by tests. The handler, its registration, its tests and its command
contracts (`FundWorkflowCommands.cs`) are gone, so the shared contract does not need to fit it.
The governed close and approval path stays `OperationsContinuityWorkflowService`. Roadmap item
`PRD-200` still needs closing in the registry.

**Validation.** Projection round-trip tests per adapted store; the search screen's existing tests.

## 2. Reporting status model in shared contracts

**Problem.** `ReportingRunStatusProjection` and the related reporting run and delivery shapes exist
only in the browser's TypeScript (`src/Meridian.Ui/dashboard/src/types/workstation-4.ts`); no C#
type of that name exists. The WPF lane is porting Reporting screens (`W8-WPF-PARITY-001`), and
CLAUDE.md requires both clients to use shared contracts rather than fork product state.

**Direction.** Define the status projection, the run-list response and the delivery record as C#
records in `Meridian.Contracts`. Have the existing reporting endpoint return them. Generate or
hand-align the TypeScript types against them. Then let WPF consume the same records. Keep `status`
as a closed set (an enum with JSON string values) rather than a free string, and include the values
the browser view model already branches on.

**Slices.** (1) C# contracts plus a serialization test that pins the JSON shape the browser reads
today. (2) Switch the endpoint to the contracts with no wire change. (3) WPF Reporting view models
consume them.

**Validation.** Contract serialization test; `npm --prefix src/Meridian.Ui/dashboard run test` for
the reporting view model; WPF view-model tests on Windows CI.

## 3. Market-data archive de-duplication (`W1-DATA-DEDUP-001`)

**Problem (new evidence).** Backfill only appends to existing files. The live duplicate check treats
the same event from different providers as different rows. The only protection is the
`SkipExistingData` default (`true` in `src/Meridian.Application/Scheduling/BackfillSchedule.cs`). With it off,
nothing removes duplicates. The new strategy builder reads this archive directly, so duplicates now
change backtest results, not just storage size.

**Direction.** Follow the registry item's exit criteria: an archive-maintenance deduplication task
that rewrites affected partitions through the existing WAL and atomic-write paths, with a dry run
that only reports. Define the duplicate key per event type (symbol, event time, and for trades the
venue trade id when present, ignoring provider), and record which provider's row was kept.
Until it lands, warn when `SkipExistingData` is turned off for a range that already has data.

**Slices.** (1) Duplicate-key definition and a dry-run report. (2) Rewrite through the atomic-write
path with a before/after count receipt. (3) Wire the scheduled Deduplication task to it, or remove
the task type. (4) Optionally run a dedupe check at strategy-builder read time.

**Validation.** Storage tests with synthetic multi-provider fixtures; a dry-run test that asserts
storage is unchanged.
