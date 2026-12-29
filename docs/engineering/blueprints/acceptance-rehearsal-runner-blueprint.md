# Blueprint — Acceptance Rehearsal Runner (Acceptance-as-Code)

**Status:** phase 1 implemented on source branch; phases 2 and 3 are design only
**Owner:** Platform Security and Governance lane
**Reviewed:** 2026-11-30
**Depth mode:** full
**Registered in:** [`docs/engineering/blueprints/README.md`](README.md)
**Related roadmap item:** `W9-REHEARSAL-012` (Declarative acceptance rehearsal runner with retained
evidence bundles). Covers all of its exit criteria.
**Builds on, does not replace:** the pilot acceptance harness
(`tests/Meridian.Tests/Integration/EndpointTests/PilotAcceptanceHarnessTests.cs`) and the seeded demo
(`W9-DEMO-002`).

> This document grants no roadmap acceptance, changes no other roadmap row's status, and is not
> production certification. File and line references in "Current state" were checked against source on
> 2026-11-30, before implementation. [Phase 1 as built](#phase-1-as-built) records what shipped and
> where it departs from the design below.

---

## Phase 1 as built

Code is in `tests/Meridian.Rehearsal.Tests`; the scenario and its hand-checked amounts are in
`tests/fixtures/acceptance-rehearsal/`. Nothing under `src/` changed.

**What runs.** `ic-two-entity-month` takes two legal entities from an empty database through 149 steps
and 42 checkpoints: structure, books, periods, chart and account bindings; three agreements with
evidence-vault documents; five accounting profiles; two principal drawdowns; a reviewed rate fixing;
floating interest, a per-annum management fee, and two scheduled months of compounding interest, each
posted at the lender and then at the borrower. Two runs give identical checkpoint results, and the
ledger audit chains verify at the end.

**Departures from the design below.**

| Design | As built | Why |
|---|---|---|
| Service steps arrive in phase 3 | A `service` step kind exists now, with a closed list of two operations: `tenancy.bindFundProfile` and `intercompany.deliverProposals` | The product has no route for either. Seven of 149 steps use them; the bundle marks each as `SERVICE` |
| Checker holds `ApproveReporting` | Both actors hold the same permissions, including `AdminMaintenance` | Journal approval and posting require `AdminMaintenance`. Maker-checker is enforced by actor name, and the scenario asserts four refused self-approvals |
| Ledger and fund-structure schemas | Ledger, fund-structure and fund-account schemas | File-backed fund accounts are refused under strict tenant enforcement |
| Background workers left running | Every hosted service is removed from the rehearsal host | The accrual schedule runner follows the scenario clock and the proposal worker a real timer; both would race the steps |
| `matchesSha256Of` assertion | Not built; assertions are `equals`, `count`, `exists`, `absent` | Nothing needed it |
| Determinism compares response hashes after removing `volatileFields` | Determinism compares checkpoint results: path, expectation, observed value, outcome | Server-generated ids differ between runs, so response hashes always differ |
| `RehearsalDatabaseFact` | `RehearsalDatabaseTheory` | Scenarios run as a theory over scenario ids |
| Vault artifacts found by linkage lookup | A step declares `retains` with the artifact id and content hash it captured | Simpler, and the reference is tied to the step that retained it |
| A `{{name}}` resolves in routes and bodies | It also resolves in capture paths, assertion paths and expected values; a filter may use a dotted name | Needed to find a record by an id captured earlier |

**Not built in phase 1.** `coverage.md` (the bundle's `summary.md` carries the same table per run), and
the `docs/development/` page is `docs/development/acceptance-rehearsal.md`.

**What the scenario does not show** is listed in `tests/fixtures/acceptance-rehearsal/README.md`. In
short: no browser or WPF surface, no rate reset, cross-currency or simple fixed-rate loan, and no
refusal paths beyond self-approval, a duplicate schedule, a repeated fee window and compounding before
earlier days are posted.

---

## Current state (source evidence)

The roadmap registry holds 21 `in_progress` and 5 `ready_for_acceptance` items. Most carry a note that
acceptance remains open, and `W13-STRAT-001` names "end-to-end rehearsal" as outstanding. Each item
needs its own manual rehearsal today. The pieces of an automated rehearsal exist but are not joined:

| Piece | Where | What it gives | What it lacks |
|---|---|---|---|
| Pilot acceptance harness | `PilotAcceptanceHarnessTests.cs` (`CreatePilotAppAsync` :493, `WritePilotReadinessArtifactAsync` :1165) | In-process TestServer host; paper session → reconciliation → report-pack governance; `W4AcceptanceFilter` verdict; `pilot-readiness.json` and `.md` | One hand-coded flow; file stores; no posted ledger |
| Seeded demo | `src/Meridian.Ui.Shared/Services/DemoWorkspaceSeeder.cs`, `DemoTenantProvisioner.cs`, `DemoTenantBlueprint.cs` | Deterministic synthetic tenant with fixed ids | In-memory governance; journal drafts only; "posted money-path stores remain PostgreSQL-gated" (`docs/product/history/w9-demo-002-closure-2026-09-16.md`) |
| Postgres rehearsals | `tests/Meridian.Tests/Integration/FreshHostAccountingRehearsalTests*.cs`, `StatementLedgerReconciliationPostgresTests.Harness.cs` | Real posted flows; BAI2 and camt.053 scenarios | Hand-built host per test class; nothing declarative |
| Golden JSON fixtures | `tests/Shared/CorporateActions/GoldenCorporateActionScenarioLoader.cs` (`LoadAll`, `Load`, `ScenarioIds`) | Declarative scenario precedent with `TheoryData` | Covers one domain |
| Evidence primitives | `Sha256Digest` (`src/Meridian.Contracts/Integrity/`), `AtomicFileWriter` (`src/Meridian.Storage/Archival/`), `IEvidenceArtifactStore`, `AccountingAuditIntegrityService` | Canonical hashing, atomic writes, retained artifacts, ledger audit-chain verification | No bundle that ties one run together; nothing signs evidence |
| CI receipt | `build/scripts/ci/integration_evidence.py` | Commit-bound receipt with sorted keys | Records suite results, not per-criterion evidence |

Three facts constrain the design:

- **Time is only partly injectable.** The code uses BCL `TimeProvider`, but few registrations exist and
  many services and endpoints read `DateTimeOffset.UtcNow` directly.
- **The mutable report-pack `/evidence-bundle` route was retired (410 Gone)** because it regenerated a
  mutable bundle. Evidence must be referenced by content hash, not regenerated.
- **There is no browser test runner and no WPF test on Linux.** Playwright is driven by Node scripts
  under `src/Meridian.Ui/dashboard/scripts/` with mocked HTTP. `tests/Meridian.Wpf.Tests` compiles as
  an empty stub off Windows; the portable seam is `tests/Meridian.Ui.Tests` over `Meridian.Ui.Services`.

## Scope

**In Scope**

- A declarative scenario format and loader.
- A rehearsal host fixture over PostgreSQL that maps the same shared endpoints the workstations use.
- Step handlers that call existing routes and services only.
- Named checkpoints mapped to roadmap exit criteria.
- A hash-bound evidence bundle per run, uploaded as a CI artifact.
- A first scenario covering the five `ready_for_acceptance` W12 intercompany items.

**Out of Scope**

- Changing any item's roadmap status. Acceptance stays the owner's decision.
- Production certification (`PRD-016`) and live-provider or live-account evidence.
- New product endpoints, contracts, migrations, or approval bypasses.
- A roadmap schema change.
- Cryptographic signing of bundles (see Open Questions).
- A native WPF UI-automation run on Linux.

**Assumptions**

- The `integration-gate` PostgreSQL service remains available to service-backed test projects.
- Scenario data is synthetic. Every bundle is labelled `synthetic-verified`.
- Existing endpoints return amounts as exact decimal strings, as the W12 items require.

**Depth Mode:** full

## Architectural Overview

### Context Diagram

```mermaid
flowchart LR
    S[Scenario JSON] --> L[RehearsalScenarioLoader]
    L --> R[RehearsalRunner]
    R --> H[RehearsalHost: TestServer + PostgreSQL]
    H --> API[Shared endpoints: /api/ledger, /api/workstation, /api/fund-structure]
    R --> C[Checkpoint evaluator]
    C --> B[RehearsalEvidenceBundleWriter]
    B --> M[manifest.json + files]
    M --> CI[CI artifact]
    M -. cited as evidence .-> REG[Roadmap registry]
```

### Design Decisions

1. **Generalise the pilot harness instead of extending the demo host.** The demo never posts to a
   ledger. The runner builds its host the way `CreatePilotAppAsync` does, but with PostgreSQL stores.
2. **Scenarios are JSON fixtures in `tests/fixtures/acceptance-rehearsal/scenarios/`.** This follows
   the golden-fixture precedent and keeps scenarios reviewable without reading C#.
3. **A new test project, `tests/Meridian.Rehearsal.Tests`.** It keeps the rehearsal out of the large
   `Meridian.Tests` assembly and lets CI run it as one named suite. Every test is
   `[Trait("Category", "Integration")]`, so `verify-dotnet` skips it and `integration-gate` runs it.
4. **Steps call HTTP routes.** A step that calls a service directly is allowed only where no route
   exists, such as recording a paper fill, and is marked `"transport": "service"` in the bundle.
5. **Approvals are explicit steps.** A scenario names the synthetic maker and checker for each governed
   action. The runner uses `CreatePermittedClient`-style permissioned clients and adds no bypass.
6. **Assertions never use wall-clock values.** A `FakeTimeProvider` is registered before
   `AddUiSharedServices`. Checkpoints assert business dates, decimal strings, statuses, and hashes.
7. **The bundle is hash-bound, not signed.** A manifest lists a SHA-256 for every file and the commit.
   Retained vault artifacts are referenced by their existing content hash, never copied or regenerated.
8. **No registry schema change.** Items cite the scenario file (`type: fixture`) and runner test
   (`type: test`) in their existing `evidence` list.

## Interface & API Contracts

All types are test-side and live in `tests/Meridian.Rehearsal.Tests`. Nothing is added to `src/`.

### Scenario file

```json
{
  "id": "ic-two-entity-month",
  "title": "Two-entity month with a floating-rate loan and a fixed management fee",
  "evidenceLabel": "synthetic-verified",
  "clock": { "start": "2026-01-31T22:00:00Z" },
  "period": { "from": "2026-01-01", "to": "2026-01-31" },
  "actors": { "maker": ["ManageLedgerReports"], "checker": ["ApproveReporting"] },
  "steps": [
    { "id": "agree-loan", "kind": "http", "actor": "maker",
      "request": { "method": "POST", "route": "/api/fund-structure/intercompany-agreements",
                   "bodyFile": "ic-two-entity-month/loan-agreement.json" },
      "capture": { "agreementId": "$.agreementId" } },
    { "id": "preview-interest", "kind": "http", "actor": "maker",
      "request": { "method": "POST", "route": "/api/ledger/intercompany/accruals/preview",
                   "bodyFile": "ic-two-entity-month/accrual-preview.json" },
      "checkpoints": ["interest-amount"] }
  ],
  "checkpoints": [
    { "id": "interest-amount",
      "covers": [ { "item": "W12-ICFLOAT-001", "criteria": [2, 3] } ],
      "assert": [ { "path": "$.totalInterest", "equals": "1234.56" } ] }
  ]
}
```

The example is illustrative: body shapes, response paths, amounts, and the permissions each route
requires are fixed when the scenario is written against source.

Rules: step ids and checkpoint ids are unique; `covers[].item` must exist in
`docs/roadmap/data/roadmap-items.yml`; `criteria` are 1-based indexes into that item's `exit_criteria`;
expected amounts are strings; `{{name}}` in routes and body files resolves from earlier `capture`
values; permission names in `actors` must be `UserPermission` members.

### C# contracts

```csharp
public sealed record RehearsalScenario(
    string Id, string Title, string EvidenceLabel,
    RehearsalClock Clock, RehearsalPeriod Period,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Actors,
    IReadOnlyList<RehearsalStep> Steps,
    IReadOnlyList<RehearsalCheckpoint> Checkpoints);

public static class RehearsalScenarioLoader
{
    public static IReadOnlyList<RehearsalScenario> LoadAll();
    public static RehearsalScenario Load(string scenarioId);
    public static TheoryData<string> ScenarioIds();
}

public interface IRehearsalStepHandler
{
    string Kind { get; }                       // "http", "advance-clock", "service"
    Task<RehearsalStepResult> ExecuteAsync(
        RehearsalStep step, RehearsalContext context, CancellationToken ct);
}

public sealed class RehearsalRunner
{
    public Task<RehearsalRunResult> RunAsync(RehearsalScenario scenario, CancellationToken ct);
}

public sealed record RehearsalCheckpointResult(
    string CheckpointId, bool Passed,
    IReadOnlyList<RehearsalCoverage> Covers,
    IReadOnlyList<string> Failures,
    string ResponseSha256);

public sealed class RehearsalEvidenceBundleWriter
{
    public Task<RehearsalBundleManifest> WriteAsync(
        RehearsalRunResult result, string outputDirectory, CancellationToken ct);
}
```

### Bundle manifest (`manifest.json`, keys sorted)

| Field | Content |
|---|---|
| `schemaVersion` | `1` |
| `scenarioId`, `scenarioSha256` | Scenario identity and the hash of its JSON |
| `commit` | `GITHUB_SHA`, or `git rev-parse HEAD` locally; `dirty: true` if the tree has changes |
| `evidenceLabel` | `synthetic-verified` |
| `verdict` | `passed` only if every checkpoint passed and the ledger audit chain verified |
| `checkpoints[]` | Id, pass/fail, covered item and criteria, response file and SHA-256 |
| `files[]` | Relative path and SHA-256 for every input, request, and response |
| `vaultArtifacts[]` | Artifact id and `ContentHashSha256` for evidence the product retained |
| `ledgerAuditIntegrity` | The `AccountingAuditIntegrityService` result |

## Component Design

- **`RehearsalHost`** — `IAsyncDisposable`. Creates a schema with `PostgresTestServer`, sets the
  `MERIDIAN_*_CONNECTION_STRING` variables inside an environment scope, registers `FakeTimeProvider`,
  calls `AddUiSharedServices`, and maps the same endpoint groups as `EndpointTestFixture`. Exposes
  `ClientFor(actor)`. Gated by a `RehearsalDatabaseFact` attribute that follows
  `LedgerDatabaseFactAttribute`: external connection string, else skip when Docker tests are disabled,
  else Testcontainers.
- **`HttpStepHandler`** — sends the request, stores the raw response, applies `capture` JSON paths.
  A non-success status fails the step unless `expectStatus` names it. That allows negative checkpoints,
  for example "an overlapping posted fee stops the draft".
- **`AdvanceClockStepHandler`** — moves the `FakeTimeProvider`; never moves it backwards.
- **`ServiceStepHandler`** — a small allow-list of named operations with no route, starting with
  `paper.recordFill` over `PaperSessionPersistenceService`.
- **Checkpoint evaluator** — JSON-path assertions: `equals`, `count`, `exists`, `absent`,
  `matchesSha256Of`. Decimal comparisons are string-exact.
- **`RehearsalEvidenceBundleWriter`** — writes files with `AtomicFileWriter.WriteAsync`, hashes with
  `Sha256Digest`, and writes `manifest.json` last. Output goes to
  `artifacts/acceptance-rehearsal/<scenarioId>/`.
- **`RoadmapCoverageTests`** — reads `roadmap-items.yml` and fails when a scenario cites an unknown
  item or a criterion index beyond that item's list. It also writes `coverage.md`, a table of item,
  criterion, checkpoint, and scenario.

## Data Flow

**Happy path**

1. xUnit enumerates `RehearsalScenarioLoader.ScenarioIds()`.
2. `RehearsalHost` creates a clean schema and boots the host.
3. `RehearsalRunner` executes steps in order and evaluates each checkpoint against its step response.
4. After the last step, the runner calls the ledger audit-integrity check and collects vault artifact
   hashes through `IEvidenceArtifactStore.FindByLinkageAsync`.
5. The bundle writer writes files and the manifest. The test asserts `verdict == "passed"`.
6. CI uploads `artifacts/acceptance-rehearsal/` beside the integration receipt.

**Error paths**

- A failed step stops the scenario. Later checkpoints are recorded as `notReached`, the bundle is still
  written with `verdict: "failed"`, and the test fails with the step id and response body.
- A failed checkpoint does not stop the scenario, so one run reports every failing criterion.
- A failed audit-chain verification fails the run even if every checkpoint passed.
- Cancellation flows through every handler; the schema is dropped on dispose.

## UI Design

Not applicable to phases 1 and 2. Phase 3 adds client checkpoints without new screens:

- **Browser:** a Node script in `src/Meridian.Ui/dashboard/scripts/` that runs Vite in
  `backend-connected` mode against a rehearsal host left in its end state, and asserts that named
  screens show the same decimal strings the API checkpoints recorded.
- **WPF seam:** `Meridian.Ui.Services` API clients called against the same host from the rehearsal
  project. Native WPF rendering stays on the Windows run and is cited separately.

## Test Plan

| Test | Proves |
|---|---|
| `RehearsalScenarioLoaderTests` | Malformed JSON, duplicate ids, unknown step kinds, and non-string amounts are rejected with the file name |
| `CheckpointEvaluatorTests` | Each assertion kind; decimal strings compare exactly (`"1.10"` ≠ `"1.1"`) |
| `RehearsalEvidenceBundleWriterTests` | Manifest hashes match file bytes; rewriting an unchanged run gives an identical manifest; a tampered file is detected |
| `RoadmapCoverageTests` | Every `covers` entry resolves to a real item and criterion |
| `RehearsalRunnerTests` (fake handlers) | Step failure stops the run and marks later checkpoints `notReached`; checkpoint failure does not stop it; cancellation propagates |
| `AcceptanceRehearsalScenarioTests` (`[RehearsalDatabaseFact]`, theory over scenario ids) | Each scenario passes end to end on PostgreSQL |
| Determinism check | Running `ic-two-entity-month` twice on one commit gives identical checkpoint response hashes |

The first four groups need no database and run in `verify-dotnet`. The last two are
`Category=Integration`.

## Implementation Checklist

### Phase 1: Foundation and the intercompany scenario

- [x] Create `tests/Meridian.Rehearsal.Tests` (central package versions; references `Meridian.TestSupport`).
- [x] Scenario records, `RehearsalScenarioLoader`, and loader tests.
- [x] `RehearsalHost`, `RehearsalDatabaseFact`, permissioned clients, `FakeTimeProvider` registration.
- [x] `HttpStepHandler`, `AdvanceClockStepHandler`, checkpoint evaluator, `RehearsalRunner`.
- [x] `RehearsalEvidenceBundleWriter` and its tests.
- [x] `RoadmapCoverageTests`. `coverage.md` was not built; each bundle's `summary.md` has the table.
- [x] Scenario `ic-two-entity-month`: agreement, reviewed rate fixings, floating accrual, compounding,
      an accrual schedule, a fixed management fee, maker-checker posting, counterpart proposal. It
      covers `W12-ICACCRUAL-001`, `W12-ICFLOAT-001`, `W12-ICCOMPOUND-001`, `W12-ICSCHEDULE-001`, and
      `W12-ICFEE-001`. Expected amounts are hand-checked in a README beside the fixture.
- [x] Register a `rehearsal-integrations` suite in `build/scripts/ci/integration_evidence.py` and the
      `service-backed-integrations` action, with bundles written inside the suite's results directory.
      This is a CI governance change and needs human review.

### Phase 2: Period-close scenarios

- [ ] Scenario `fund-month-close`: camt.053 and BAI2 statement import (preview, commit), reconciliation
      run, break review, recurring journal occurrences, close-management preparation and sign-offs,
      reporting run (validate, submit, approve, release), NAV comparison.
- [ ] Map checkpoints to `W10-RECON-001`, `W10-JRNL-001`, `W10-SEAM-001`, `W10-MARK-001`, and
      `W10-PROV-001` criteria that an automated synthetic run can show. Criteria that need live
      operator evidence stay unmapped and are listed as such in `coverage.md`.
- [ ] Negative checkpoints: stale mark blocks close readiness; an unapproved accrual blocks release.

### Phase 3: Clients and trading

- [ ] `ServiceStepHandler` with `paper.recordFill`; Alpaca `trade_updates` replay from recorded
      synthetic JSON.
- [ ] Browser checkpoint script and `Meridian.Ui.Services` client checkpoints.
- [ ] Scenario for the `W13-STRAT-001` end-to-end rehearsal criterion.

### Wrap-up (each phase)

- [x] (phase 1) Update `W9-REHEARSAL-012` status and evidence; add `fixture` and `test` evidence entries to the
      items a scenario covers, without changing their status.
- [x] (phase 1) Update this blueprint's status line and the register row.
- [x] (phase 1) Document the local run command in `docs/development/acceptance-rehearsal.md`.

## Open Questions

1. **Signing.** Is a commit-bound SHA-256 manifest enough for owner acceptance, or should bundles be
   signed? Signing needs a key-custody decision and may belong with `W14-ATTEST-001`.
2. **Retention.** CI artifacts expire. Should an accepted item's bundle manifest be committed under
   `docs/roadmap/snapshots/` as its `status_detail`?
3. **New project or `Meridian.Tests`?** A new project needs a suite entry in the governed integration
   contract. Placing the runner inside `Meridian.Tests` avoids that but grows a large assembly.
4. **Which criteria count as machine-verifiable?** The owner decides, per item, which exit criteria a
   synthetic rehearsal can support and which need live or Windows evidence.
5. **Seeding reuse.** Should scenarios start from `DemoTenantBlueprint` data, or from their own
   fixtures only? This design assumes their own fixtures so that demo changes cannot alter evidence.

## Risks

| Risk | Mitigation |
|---|---|
| A passing rehearsal is read as acceptance or certification | The manifest carries `synthetic-verified`; the runner never edits the registry; the header and roadmap note say so |
| Scenarios assert whatever the code returns today | Expected amounts are hand-checked and documented beside the fixture, as the recurring-journal golden fixtures are |
| Wall-clock leakage makes runs differ | Assertions exclude timestamps; the determinism check compares response hashes after removing fields listed in a per-scenario `volatileFields` list |
| The scenario format grows into a programming language | Only three step kinds; no branching or loops; anything more is a C# handler with a name |
| Longer `integration-gate` runs | One schema per scenario; scenarios run in parallel; phase 1 adds one scenario |
| Routes or contracts change and scenarios rot | Scenarios run on every PR in `integration-gate`, so a contract change fails the PR that makes it |
