---
name: meridian-code-review
description: >
  Code review and architecture compliance skill for Meridian. Use when the user asks to review,
  audit, refactor, or improve Meridian C# or F# code, or when shared files mention MVVM,
  ViewModels, code-behind cleanup, performance, pipeline throughput, provider implementations,
  backfill logic, data integrity, error handling, test quality, ProviderSdk compliance, dependency
  violations, JSON source generators, hot config reload, WPF architecture, storage sinks, WAL
  correctness, or AtomicFileWriter usage. Trigger even without naming the project if code references
  Meridian namespaces, BindableBase, EventPipeline, IMarketDataClient, IStorageSink,
  WriteAheadLog, AtomicFileWriter, or ProviderSdk types.
license: See repository LICENSE
last_updated: 2026-12-09
compatibility: >
  Portable Agent Skill package for Agent Skills-compatible hosts. Reads repository files, optional
  reference bundles, and Python helper scripts for evals, packaging, and deterministic validation.
metadata:
  owner: meridian-ai
  version: "1.2"
  spec: open-agent-skills-v1
---
# Meridian Code Review

**Last Updated:** 2026-12-09

> **GitHub Copilot / Actions equivalent:** [`.github/agents/code-review-agent.md`](../../../.github/agents/code-review-agent.md) — same lens framework as a GitHub agent definition.
> **Navigation index:** [`docs/ai/skills/README.md`](../../../docs/ai/skills/README.md)
> **Shared project context:** [`../_shared/project-context.md`](../_shared/project-context.md) — authoritative stats, file paths, provider list, ADR table.

## Integration Pattern

Every code review task follows this 4-step workflow:

### 1 — GATHER CONTEXT
- Record the inspected commit, PR base/head when applicable, and relevant local changes; read the actual diff and recheck the head before finalizing if it may have moved
- Read the current issue or PR when accessible; treat old reviews as leads and report unavailable evidence
- Read the relevant source, contracts, consumers, and tests, including browser TypeScript/React when in scope; `python3 build/python/cli/buildctl.py impact --base origin/main` lists the projects, WPF files, browser mirrors and financial review lanes that name each changed or removed type (a text heuristic, not proof)
- Check `docs/ai/ai-known-errors.md` for recurring agent mistakes that apply

### 2 — ANALYZE & PLAN (Agents)
- Identify which of the 7 lenses apply to the files under review
- For multi-file reviews, map cross-file relationships before running any lens
- Keep review-only tasks read-only; edit only when the user request or existing session authorizes fixes

### 3 — EXECUTE (Skills + Manual)
- Run applicable lenses and produce the review output (refactored code or categorized findings)
- For each material finding, state the triggering input/state, expected versus actual behavior, downstream consequence, and a focused regression scenario
- Distinguish reproduced failures, static tracing, and unresolved hypotheses; use fix snippets only when useful and supported by inspected contracts

### 4 — COMPLETE (MCP)
- Commit the refactored files (if in refactor mode)
- Create a PR via GitHub with a summary of findings and changes, only if the developer asked for one
- Report findings to the developer, with severity, evidence, and residual risk; the developer decides on merge. This review is AI critique, not independent human review

---

## Bundled Resources

```
meridian-code-review/
├── SKILL.md                      ← you are here
├── agents/
│   └── grader.md                 ← assertions grader for evals; read when grading test runs
├── references/
│   ├── architecture.md           ← deep project context: solution layout, dependency graph,
│   │                               pipeline design, WPF layer, provider/backfill, F# interop,
│   │                               testing conventions, ADRs — read for deep review context
│   └── schemas.md                ← JSON schemas for evals.json, grading.json, benchmark.json
├── evals/
│   ├── evals.json                ← eval set (12 test cases with assertions)
│   └── benchmark_baseline.json  ← accepted pass-rate baselines per eval (regression floor)
├── eval-viewer/
│   ├── generate_review.py        ← launch the eval review viewer
│   └── viewer.html               ← the viewer HTML
└── scripts/
    ├── aggregate_benchmark.py    ← aggregate grading results into benchmark.json
    ├── run_eval.py               ← run a single eval
    ├── package_skill.py          ← package this skill into a .skill file
    └── utils.py                  ← shared utilities
```

**When to read [`references/architecture.md`](references/architecture.md)**: Full solution layout, exact dependency rules, storage sink patterns, WAL guarantees, WPF MVVM patterns, backfill architecture, F# interop boundary rules, testing conventions, and ADR quick reference.

**When to read [`agents/grader.md`](agents/grader.md)**: Grading assertions for eval runs; use when evaluating code review output against `evals/evals.json`.

**When to read [`references/schemas.md`](references/schemas.md)**: JSON schemas for `evals.json`, `grading.json`, and `benchmark.json`.

**When to read `../_shared/project-context.md`**: Platform framing, abstraction paths, and validation routing. Verify changing facts against the inspected revision; a context snapshot is not automatically current.

---

A unified code review skill that catches architecture violations, performance anti-patterns, error handling gaps, test quality issues, provider compliance problems, and storage/pipeline integrity issues in the Meridian codebase.

## Context: What This Project Is

Meridian is a .NET 10 fund-management and trading-platform system with F# domain models, provider-backed market data, backtesting, execution, risk, ledger, reconciliation, and governed reporting surfaces. The browser workstation under `src/Meridian.Ui/dashboard/` and the reactivated WPF desktop workstation under `src/Meridian.Wpf/` are two active co-equal operator UI lanes; WPF's current focus is web-UI parity over shared contracts. Shared services flow through `src/Meridian.Ui.Services/` and `src/Meridian.Ui.Shared/`.

**Review anchors (verify against current source and applicable ADRs):**
- WPF is the Windows desktop lane; browser and WPF workstations consume shared contracts. Check platform dependencies at their actual project boundary.
- Inspect bounded channels, Write-Ahead Logging, batched flushing, and backpressure where the changed workflow uses them. Select review depth from the changed behavior, not a historical assessment of one UI lane.
- `Meridian.ProviderSdk` defines clean interfaces for provider implementations.
- F# domain models in `Meridian.FSharp` require care at C#/F# interop boundaries.
- Preserve the owning storage contract: use `AtomicFileWriter` for atomic replacement where required, and inspect the existing WAL/append/flush protocol before classifying direct I/O as unsafe.

---

## Multi-File Review Mode

When the user shares **2 or more files** together, activate multi-file review mode:

1. **Map relationships first.** Before running any lens, identify how the files relate: View + ViewModel pair? Provider + its test? Sink + its consumer? Output this map explicitly: `**File relationships:** DashboardPage.xaml.cs (View) ↔ DashboardViewModel.cs (ViewModel)`.

2. **Cross-file checks.** Run these in addition to the per-file lens checks:
   - **View/ViewModel pair**: Does the View's XAML bind to properties/commands that actually exist on the ViewModel? Does the ViewModel expose all state the View needs?
   - **Provider + test pair**: Does the test exercise the reconnection path? The rate-limiting path? The `DisposeAsync` cancellation path?
   - **Sink + consumer**: Does the consumer call `FlushAsync` after the write loop? Does it `await using` the sink?
   - **Service + interface**: Does the implementation satisfy ALL interface methods with correct signatures?

3. **Dependency check section.** Add a `## Cross-File Dependencies` section to the review output listing any cross-file contract violations found.

---

## Review Framework: 7 Lenses

Apply relevant lenses based on what the code does. Not every lens applies to every file — use judgment.

The severity labels below are triage prompts, not automatic findings. Confirm a reachable failure
and its consequence before assigning severity. A pattern match, an untested hypothesis, or a style
preference is not proof of data loss or a critical defect. Verify exceptions and supported contracts
in current source; distinguish introduced defects from pre-existing issues.

### Lens 1: MVVM Architecture Compliance
*Apply to: `.xaml.cs` files, `ViewModels/`, `Views/`*

- **CRITICAL**: Business logic in code-behind (rate calculations, data transformations, state management)
- **CRITICAL**: Service dependencies injected into `Page`/`Window` constructor instead of ViewModel
- **CRITICAL**: Direct UI element manipulation (`PublishedCount.Text = ...`)
- **WARNING**: `DispatcherTimer` in code-behind — use `PeriodicTimer` in ViewModel
- **WARNING**: `FindResource()` called on every update — cache as static field
- **WARNING**: Timer interval hardcoded — bind it to an options class instead of a literal
- **WARNING**: Click handlers containing business logic — convert to `RelayCommand`
- Refactored ViewModels must inherit `BindableBase`, use `SetProperty`, expose `RelayCommand` instances.

### Lens 2: Real-Time Performance
*Apply to: pipeline code, hot-path event processing, flush loops*

- **CRITICAL**: `Channel.CreateUnbounded<T>()` — must use `EventPipelinePolicy.*.CreateChannel<T>()` (ADR-013)
- **CRITICAL**: `.Wait()` / `.Result` blocking — causes deadlocks and thread pool starvation
- **CRITICAL**: `Dispatcher.Invoke` (synchronous) in event handlers — use `InvokeAsync`
- **WARNING**: `.ToList()`, `.Where()`, `.Select()` LINQ in flush loops — hot-path allocation
- **WARNING**: `LogDebug`/`LogTrace` in production hot paths — use Prometheus counters instead
- **WARNING**: `new byte[]` buffer allocations per-event — use `ArrayPool<T>` or reuse
- **WARNING**: Missing `CancellationToken` in `ReadAllAsync`/`WriteAsync` calls
- **INFO**: String interpolation in any log call — use structured logging (semantic params)

### Lens 3: Error Handling & Resilience
*Apply to: services, providers, orchestrators*

- **CRITICAL**: `catch (Exception)` that swallows `OperationCanceledException` — must re-throw or check `ct.IsCancellationRequested`
- **CRITICAL**: `throw new Exception(...)` — use project exception hierarchy from `Core/Exceptions/`
- **WARNING**: Missing `CancellationToken` parameter on async methods
- **WARNING**: `DisposeAsync` not cancelling outstanding operations before closing connections
- **WARNING**: Missing `FlushAsync` call on `IStorageSink` after write loop completes
- **WARNING**: No retry/backoff on transient provider errors
- **INFO**: Missing progress reporting on long-running operations (backfill, bulk export)

### Lens 4: Test Code Quality
*Apply to: test files (`*Tests.cs`, `*.Tests/`)*

- **CRITICAL**: `async void` test methods — xUnit won't await them; tests silently pass on any failure
- **WARNING**: Shared static mutable state between tests — violates isolation
- **WARNING**: `Task.Delay(N)` for timing synchronization — use `TaskCompletionSource` or `SemaphoreSlim`
- **WARNING**: `Assert.True(true)` or `Assert.NotNull(obj)` with no semantic meaning
- **WARNING**: `pipeline.Dispose()` instead of `await pipeline.DisposeAsync()` for `IAsyncDisposable`
- **WARNING**: Missing `using`/`await using` for `IDisposable`/`IAsyncDisposable` test subjects
- **INFO**: Test name doesn't follow `MethodUnderTest_Scenario_ExpectedBehavior` convention
- **INFO**: Missing `CancellationToken` with timeout — tests can hang indefinitely

### Lens 5: Provider Implementation Compliance
*Apply to: `Adapters/*/`, `IMarketDataClient` implementations, `IHistoricalDataProvider` implementations*

- **CRITICAL**: No reconnection logic on WebSocket disconnect
- **CRITICAL**: No rate limit handling via `ProviderRateLimitTracker`
- **WARNING**: `IOptions<T>` for settings that may change at runtime — use `IOptionsMonitor<T>`
- **WARNING**: `JsonSerializer.Serialize/Deserialize` without source-generated context (ADR-014)
- **WARNING**: `CancellationToken.None` passed to async operations — should forward the `ct` parameter
- **WARNING**: Buffer allocation per-receive — reuse or pool
- **WARNING**: Missing null-guard before `_ws!` — state check required
- **WARNING**: Missing `[ImplementsAdr]` attribute on provider class
- **INFO**: Missing `[DataSource("provider-name")]` attribute

### Lens 6: Cross-Cutting Concerns
*Apply to: all files*

- **CRITICAL**: Any `using Windows.*` or UWP APIs in platform-neutral projects (`Ui.Services`, `Ui.Shared`, `Domain`, `Application`)
- **CRITICAL**: Reverse dependency — `Ui.Services` referencing `Wpf` host types
- **CRITICAL**: `ProviderSdk` or `FSharp` importing anything except `Contracts`
- **WARNING**: F# discriminated union matching with `_ =>` catch-all — exhaustive matching required
- **WARNING**: `FSharpOption<T>` accessed via null check instead of `.IsSome`/`.Value`
- **WARNING**: F# record property assignment from C# — use `with` expressions
- **WARNING**: `<PackageReference Include="Foo" Version="1.0" />` — CPM violation (NU1008)
- **INFO**: Missing `sealed` on concrete classes not designed for inheritance

### Lens 7: Storage & Pipeline Integrity *(new)*
*Apply to: `IStorageSink` implementations, `WriteAheadLog`, storage services, pipeline flush code*

- **CRITICAL**: Bypassing the sink's required atomic replacement or WAL/append/flush protocol so a reachable crash loses or corrupts accepted records; establish the failure path before recommending `AtomicFileWriter`
- **CRITICAL**: `WriteAheadLog.FlushAsync()` not called before `DisposeAsync()` — WAL entries lost on crash
- **CRITICAL**: `IStorageSink.FlushAsync()` not called after write loop — in-flight events lost on graceful shutdown
- **CRITICAL**: `JsonSerializer.Serialize/Deserialize` without source-generated context in a storage path (ADR-014)
- **WARNING**: `IStorageSink` implementation not implementing `IFlushable` — shutdown ordering broken
- **WARNING**: WAL entry written after in-memory enqueue — write WAL first, then enqueue (crash safety requires this order)
- **WARNING**: Storage sink not registered via `[StorageSink]` attribute — will not be discovered by `StorageSinkRegistry`
- **WARNING**: Parquet conversion triggering during active writes — should only run after session close or explicit compaction trigger
- **WARNING**: Retention policy engine running without acquiring a file lock — may compact files being actively written
- **INFO**: Storage path construction not using `StorageOptions.GetPath(...)` helper — inconsistent naming across org modes
- **INFO**: Missing checksum validation on WAL replay — silent data corruption on replay

### Level 2/3 Financial & Security Invariants *(overlay)*
*Apply to: ledger/accounting, storage migrations, Security Master, provider adapters, shared domain contracts, money movement, trading/execution, authentication, secrets, deployment (Level 2/3 in [`docs/ai/solo-developer-workflow.md`](../../../docs/ai/solo-developer-workflow.md)). Run alongside the numbered lenses.*

- **CRITICAL**: Unbalanced journal entries (debits != credits) or mutation of posted/immutable ledger records instead of reversing entries
- **CRITICAL**: Non-idempotent posting, import, or retry path (duplicate effects on replay); writes into a locked accounting period
- **CRITICAL**: Non-deterministic replay (wall-clock, random, unordered iteration) in event-sourced or reconciliation logic; missing source provenance on imported or derived financial data
- **CRITICAL**: Missing authorization or tenancy isolation on an endpoint or read model; secrets in code, logs, or fixtures; destructive migration without a recovery path
- **CRITICAL**: Error path that fails open (allows trade, approval, or posting on exception or missing data) instead of failing closed

This review is AI critique from a separate agent, not independent human review; do not state or imply human approval. Level 3 owner acceptance is recorded by the owner.

---

## Review Output Format

Lead with findings in severity order. For each material finding include the inspected revision,
source path and symbol (line references when available), triggering state, expected versus actual
behavior, downstream consequence, and a focused regression scenario. Identify whether it was
reproduced or established by static tracing. Keep a proposed fix proportional to the evidence.

For review-only requests, return findings without editing or publishing. For authorized fixes,
make targeted changes and explain them in the review or PR; do not require permanent `[Mx]`/`[Px]`
review annotations in production code. Preserve independent human-review requirements where the
task or repository requires them; an AI review is not approval.

If no material findings are found, say so for the inspected scope. Report exact validation outcomes,
including skipped, blocked, or not-run checks. A green CI run is evidence for its covered checks,
not proof that every financial scenario is correct.

### Optional fix illustration

Use a short diff only when it clarifies a verified finding. Inspect the actual API before showing
a code change; label a conceptual sketch rather than calling uncompiled code complete.

Severity: reserve **CRITICAL** for consequential, reachable correctness/security failures; use
**WARNING** for material lower-impact defects or demonstrated architectural risk, and keep **INFO**
maintainability suggestions separate from blocking findings.


---

## Project-Specific Conventions to Enforce

See `../_shared/project-context.md` § "Naming & Coding Conventions" for the full table. Key conventions:

- **Naming:** Async suffix, `ct`/`cancellationToken`, `_` prefix for fields, `I` prefix for interfaces
- **Logging:** Structured logging with semantic params — never string interpolation in log calls
- **Architecture:** Reuse the owning channel policy and storage durability contract; verify when `EventPipelinePolicy.*.CreateChannel<T>()` and `AtomicFileWriter` apply
- **Serialization (ADR-014):** Source-generated `MarketDataJsonContext` — never reflection-based serialization
- **Hot config:** `IOptionsMonitor<T>` for runtime-changeable settings; `IOptions<T>` only for startup-static config
- **Desktop:** WPF only — UWP fully removed; `Ui.Shared` and `Ui.Services` must stay platform-neutral
- **F# interop:** Handle `FSharpOption<T>` properly; exhaustive pattern matching on all DU cases; no property setters on F# records
- **Benchmarks:** `[MemoryDiagnoser]`, `[GlobalSetup]`, `[Benchmark(Baseline = true)]`, zero-allocation targets
- **CPM:** No `Version=` attribute on `<PackageReference>` items (causes NU1008)
- **ADR compliance:** `[ImplementsAdr("ADR-XXX", "reason")]` on all provider and pipeline implementations

---

## Running Evals (for skill development)

To test or improve this skill using the bundled eval set:

**1. Run a test case manually** (Claude.ai — no subagents):
Read `evals/evals.json`, pick a prompt, follow this skill's instructions to produce the review output, save to a workspace dir.

**2. Grade the output**:
Read `agents/grader.md` and evaluate the assertions from `evals/evals.json` against the output. Save results to `grading.json` alongside the output.

**3. View results**:
```bash
python eval-viewer/generate_review.py \
  --workspace <path-to-workspace>/iteration-1 \
  --skill-name meridian-code-review \
  --static /tmp/mdc_review.html
```
Then open `/tmp/mdc_review.html` in a browser.

**4. Aggregate benchmark**:
```bash
python -m scripts.aggregate_benchmark <workspace>/iteration-1 --skill-name meridian-code-review
```

The aggregator will compare results against `evals/benchmark_baseline.json` and warn if any eval drops more than 10 percentage points below its accepted baseline.

**5. Package the skill** when done:
```bash
python scripts/package_skill.py /tmp/meridian-code-review
```

See [`references/schemas.md`](references/schemas.md) for full JSON schemas.
