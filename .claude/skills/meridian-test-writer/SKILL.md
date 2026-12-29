---
name: meridian-test-writer
description: >
  Write or expand Meridian unit, regression, integration, provider, accounting, valuation,
  replay, and workstation tests with scenario-first inputs and independent expected outcomes.
  Use for missing coverage, financial invariants, wire-format failures, persistence/recovery,
  browser or WPF behavior, and requests to prove how Meridian handles a specific event.
license: See repository LICENSE
compatibility: >
  Portable Agent Skill package for Agent Skills-compatible hosts. Reads repository files plus
  the bundled test pattern reference; no special runtime beyond standard markdown/resource loading.
metadata:
  owner: meridian-ai
  version: "1.3"
  spec: open-agent-skills-v1
---

# Meridian Test Writer

Write scenario-first regression tests with independently stated expected outcomes. Name the
market, accounting, operational, or user scenario; choose the smallest real code path that can
expose the defect. Use focused unit tests for pure calculations and multi-layer tests when the
failure crosses a boundary. A named market scenario does not require a full host or live account.

Read `../_shared/project-context.md` before choosing the correct test project.
Follow repository operating policy and proportional verification tiers.
Read `references/test-patterns.md` for project routing, independent financial examples, and
provider admission cases. Inspect existing source and test helpers before copying scaffolding.

## Use When

Use this skill to add or repair unit, regression, integration, provider, financial, or workstation
tests for Meridian. Follow xUnit + FluentAssertions and NSubstitute in .NET projects, and existing
Vitest/Testing Library patterns for the browser dashboard.

Trigger examples:

- "Write regression tests for the paper-session replay bug."
- "Prove a missing quote cannot become a zero valuation."
- "Add tests for a pure accrued-interest calculation."

## Do Not Use When

Use `meridian-code-review` to identify gaps without editing, `meridian-blueprint` for a future test
strategy, and `meridian-implementation-assurance` for broader implementation acceptance.

Non-trigger examples:

- "Review this diff and tell me if tests are missing."
- "Design the testing approach for a future feature."
- "Certify this completed implementation."

## Workflow

1. Record the inspected revision, defect or acceptance criterion, and relevant existing coverage.
   Confirm the issue still exists and check active PR overlap before duplicating tests.
2. State the scenario, inputs, expected result, and reason for that expectation before coding.
   Derive financial expected values independently of the implementation under test.
3. Trace the full code path to the business-observable outcome, then select its smallest relevant
   test boundary. For a parser defect, exercise real parsing; for persistence/replay, include the
   actual store/reconstruction; for a UI mapping defect, include the real read-model/UI boundary.
4. Select the owning test project from current project references and neighboring tests. The
   reference map is a starting point, not an instruction to put every backend test in Meridian.Tests.
5. Choose deterministic synthetic inputs. Use `MarketScenarioBuilder` for trade/quote sequences
   when it fits; explicit prices, dates, and balances are preferred for independently calculable
   financial cases. State their units and economic meaning.
6. Cover the happy path, relevant error path, boundary cases, cancellation path, and cleanup.
   For regressions, demonstrate failure on the old behavior when practical; never weaken correct
   assertions to match the current implementation.
7. Run the narrowest test command after the appropriate build. Report counts and prerequisites,
   including skipped, failed, blocked, and not-run checks separately.

## Independent Financial Expectations

- Calculate the oracle from declared contractual terms, accounting identities, a hand-worked small
  example, or a genuinely independent trusted method. Do not call the same pricing or mapping
  helper to generate both expected and actual values.
- State currency, units, dates, day-count/calendar, price basis, precision, and tolerance when they
  affect the result. A tolerance must follow rounding/numerical behavior, not conceal a mismatch.
- Test missing versus zero, unsupported versus empty, stale versus current, and incomplete versus
  complete observations as distinct cases. Include both value and provenance assertions.
- For ledger changes, assert journal accounts and amounts, balance per currency, no duplicate
  posting on retry, immutable posted entries, period locks, and reversal/replay outcomes as relevant.
- For schedules and as-of behavior, use fixed dates with a boundary immediately before and after
  the event. Expected dates must not be produced by the scheduling function under test.
- Assert absence of writes, orders, or activation when a rejected request must have no side effects.

## Provider Tests

Inspect official docs and recorded fixtures for the exact endpoint/feed before constructing wire
payloads. Verify required identity, nested contract terms, timestamp units, completeness markers,
and raw/adjusted basis. Preserve parser coverage; returning a preconstructed domain object from a
mock cannot prove wire-format behavior. Use a stub HTTP handler and capture actual requests.

Include later-page failure, repeated/unsafe cursors, wrong instrument, absent required fields,
missing prices, delayed feeds, and caller cancellation where applicable. Reuse the owning
provider's existing unavailable/incomplete contract; never assert empty success for arbitrary errors.

## Async And Resource Rules

- Use `async Task`, never `async void`; synchronous pure tests may return `void`.
- Use a timeout-backed `CancellationTokenSource` where the API accepts cancellation, plus a bounded
  wait when needed to stop a test hanging if the SUT ignores the token. A timeout token alone does
  not bound a noncooperative operation.
- Use `await using` for `IAsyncDisposable` and deterministic cleanup for files, servers, and tasks.
- Prefer a controllable clock, completion signal, or barrier over `Task.Delay` synchronization.
- Use NSubstitute for substitutable interfaces; do not introduce Moq or mock the logic under test.
- Avoid shared mutable static state. Keep temporary stores isolated per test.
- Name unit tests `MethodUnderTest_Scenario_ExpectedBehavior` and multi-layer tests
  `Scenario_MarketCondition_SystemBehavior`; document the protected failure mode for scenario classes.

## Validation

- Build and run the affected test project/filter; use package-local browser commands for Vitest.
- Read the result line and confirm the tests you added are in the count. `dotnet test --filter` exits 0
  when the filter matches nothing; `python build/python/cli/buildctl.py test --project <csproj> --filter <expr>`
  exits 3 for that case. A run of zero tests is not validation evidence.
- Use the existing PostgreSQL gates/isolated integration environment for persistence changes.
  Inspect whether database-gated tests actually ran; a green run with those tests skipped does
  not verify persistence. Never replace the required store with an in-memory fake to claim parity.
- On non-Windows hosts, distinguish WPF source inspection or cross-compilation from Windows runtime tests.
- Report exact commands, revision/configuration, executed counts, failures, skips and their reasons,
  and remaining untested behavior. Expand only for a concrete risk or repository-required gate.
- Skill text checks and deterministic example controls assess guidance only, not test quality in
  practice. A separate scenario run is needed to evaluate instruction behavior.

## Handoffs

- Take actionable regression findings from `meridian-code-review`.
- Use `meridian-provider-builder` when provider implementation must change to satisfy the contract.
- Give `meridian-implementation-assurance` the assertions, actual run evidence, and explicit gaps.

## Output Standards

- Name each protected scenario, actual boundary exercised, and business-observable outcome.
- Explain how expected financial results were derived independently and what was not exercised.
- Report exact validation results; do not count scaffolds, discovered tests, or skips as passed tests.
- For provider coverage, identify `synthetic-verified`, `live-verified`, `live-untested`, or
  `unsupported` evidence per stated capability/run. Synthetic success does not prove live compatibility;
  live credentials are not a prerequisite for ordinary regression work.
