# Meridian — Architecture Reference

**Last Updated:** 2026-12-13

> **Last verified:** 2026-12-13 | **Refresh:** `python3 build/scripts/ai-repo-updater.py audit`
>
> Read this file when you need deep context on project structure, dependency rules, or specific subsystem design to give accurate review feedback. For current statistics, provider list, and key abstraction file paths, see [`../_shared/project-context.md`](../../_shared/project-context.md) which is the single authoritative source.

## Table of Contents

1. [Project Overview](#1-project-overview)
2. [Solution Layout](#2-solution-layout)
3. [Dependency Graph](#3-dependency-graph)
4. [Core Abstractions](#4-core-abstractions)
5. [Pipeline Architecture](#5-pipeline-architecture)
6. [Operator UI Layers](#6-operator-ui-layers)
7. [Provider & Backfill Architecture](#7-provider--backfill-architecture)
8. [F# Domain Models](#8-f-domain-models)
9. [Testing Architecture](#9-testing-architecture)
10. [Naming & Coding Conventions](#10-naming--coding-conventions)
11. [ADR Quick Reference](#11-adr-quick-reference)
12. [Storage & Pipeline Integrity Rules](#12-storage--pipeline-integrity-rules)

---

## 1. Project Overview

Meridian is a .NET 10 fund-management and trading-platform application with F# domain models, provider-backed market data, historical backfill, backtesting, execution, risk, ledger, reconciliation, and governed reporting surfaces. Operator UI work runs across two active, co-equal lanes: the browser workstation under `src/Meridian.Ui/dashboard/` and the WPF desktop workstation under `src/Meridian.Wpf/`, whose current focus is web-UI parity (`W8-WPF-PARITY-001`). Shared services flow through `src/Meridian.Ui.Services/` and `src/Meridian.Ui.Shared/`. **UWP was fully removed.**

**Performance contract**: millisecond-accurate timestamping of market events. UI work must never starve the data pipeline.

**Scale**: do not quote file or test counts from this reference. Use the generated sources listed in Section 2, which are rebuilt from the tree.

---

## 2. Solution Layout

This reference no longer embeds a repository tree. Hand-maintained trees here drifted badly (an
earlier copy described `src/Meridian/Domain/` and `src/Meridian/Infrastructure/` folders and about
ten projects; the solution now has more than forty `src/` projects). Use the maintained sources:

| Need | Source |
|---|---|
| Project list, layer ownership and allowed references | [`docs/architecture/module-map.md`](../../../../docs/architecture/module-map.md) |
| Repository map | [`docs/architecture/project-structure.md`](../../../../docs/architecture/project-structure.md) |
| Subsystem routing and entrypoints | [`docs/ai/generated/repo-navigation.md`](../../../../docs/ai/generated/repo-navigation.md) |
| Per-module owner, README and narrowest validation command | [`docs/source/data/source-modules.yml`](../../../../docs/source/data/source-modules.yml) |

Review-relevant anchors that stay stable:

- `src/Meridian/` is the host entry point; `src/Meridian.Ui/dashboard/` is the browser workstation
  source and `src/Meridian.Ui/` has no project file.
- `src/Meridian.Ui.Services/` and `src/Meridian.Ui.Shared/` are the shared, platform-neutral UI
  service and endpoint layers consumed by both the browser host and `src/Meridian.Wpf/`.
- `src/Meridian.Contracts/` is the leaf contract project; `src/Meridian.ProviderSdk/` depends on
  Contracts only.
- Tests live in one project per area under `tests/` (for example `tests/Meridian.Tests/`,
  `tests/Meridian.Wpf.Tests/`, `tests/Meridian.FSharp.Tests/`). Use
  `python build/python/cli/buildctl.py recommend-validation` to pick the project for a change.

---

## 3. Dependency Graph

Do not review against a remembered graph. The project references change, and a stale list makes
valid references look like violations. Check the edge under review against these sources:

- `docs/architecture/layer-boundaries.md` and `docs/architecture/module-map.md` — the allowed
  directions and layer ownership.
- The `<ProjectReference>` items in the changed project's `.csproj` / `.fsproj` — what is
  referenced today.
- `tests/Meridian.Tests/Architecture/` — the enforced project-reference and namespace rules.

Facts that are stable enough to state here:

- `Meridian.Contracts` is the leaf project; it references no other Meridian project.
- `Meridian.ProviderSdk` references `Meridian.Contracts` only.
- `Meridian.Ui.Services` references `Meridian.Ui.Shared`, not the reverse.
- The F# projects reference more than Contracts (`Meridian.FSharp` also references Identity and
  the Execution and Backtesting SDKs), so "F# depends on Contracts only" is not a rule.

**Still review violations to flag:**
```
Ui.Services / Ui.Shared → Wpf host types or WPF-only APIs  (reverse dependency, platform leak)
Any shared project      → WinRT (Windows.*) APIs           (UWP was removed)
Wpf                     ↔ Web host                         (host-to-host coupling)
Contracts               → any other Meridian project       (Contracts is the leaf)
ProviderSdk             → anything except Contracts        (keep the SDK thin)
```

---

## 4. Core Abstractions

### IMarketDataClient
```csharp
// src/Meridian.ProviderSdk/IMarketDataClient.cs (abridged; read the file for the full contract)
public interface IMarketDataClient : IProviderMetadata, IAsyncDisposable
{
    Task ConnectAsync(CancellationToken ct = default);
    Task DisconnectAsync(CancellationToken ct = default);
    int SubscribeMarketDepth(SymbolConfig cfg);
    void UnsubscribeMarketDepth(int subscriptionId);
    int SubscribeTrades(SymbolConfig cfg);
    void UnsubscribeTrades(int subscriptionId);
}
```
There is no `SubscribeAsync` or `StreamEventsAsync`; providers publish events through the collectors
they are given, not by returning an `IAsyncEnumerable`.

### IStorageSink
```csharp
// src/Meridian.Storage/Interfaces/IStorageSink.cs (abridged)
public interface IStorageSink : IAsyncDisposable
{
    ValueTask AppendAsync(MarketEvent evt, CancellationToken ct = default);
    Task FlushAsync(CancellationToken ct = default);
}
```

### EventPipeline
The central coordinator. Uses `System.Threading.Channels.BoundedChannel<T>` internally.
- Default capacity: 100,000 events (constructor default; `EventPipelinePolicy` presets override it)
- Backpressure comes from `EventPipelinePolicy`. Durable streaming uses `Wait` and the default policy uses `DropOldest`.
- Batch flush: configurable size + timeout
- The consumer flushes the WAL before writing the batch to storage.

### BindableBase
```csharp
public abstract class BindableBase : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool SetProperty<T>(ref T field, T value,
        [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        RaisePropertyChanged(propertyName);
        return true;
    }

    protected void RaisePropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
```

### RelayCommand
```csharp
public class RelayCommand : ICommand
{
    private readonly Action<object?> _execute;
    private readonly Func<object?, bool>? _canExecute;

    public RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null) { ... }
    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;
    public void Execute(object? parameter) => _execute(parameter);
    public event EventHandler? CanExecuteChanged;
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
```

---

## 5. Pipeline Architecture

```
Provider(s)  →  IMarketDataClient
                     │
                     ▼ (collectors publish MarketEvent)
                EventPipeline
                     │
          BoundedChannel<MarketEvent>  ←── backpressure (policy capacity and full mode)
                     │
             batched consumer
                     │
            ┌────────┴────────┐
            ▼                 ▼
         WAL File        IStorageSink(s)
       (durability)    (JSONL / Parquet)
```

**Hot-path rules** (enforce in reviews):
- No allocations per-event beyond the `MarketEvent` struct itself
- No LINQ in the ingest or flush loop
- No logging at Debug/Trace in production hot paths — use counters instead
- `Span<T>` / `Memory<T>` for buffer operations
- No reflection-based JSON serialization — source generators only (ADR-014)

---

## 6. Operator UI Layers

### MVVM Role Assignments

| Concern | Correct Location |
|---|---|
| UI state (loading, error messages) | ViewModel property |
| Domain data (event counts, symbols) | ViewModel property |
| Start/stop collector | ViewModel command → Ui.Services |
| Timer for periodic refresh | ViewModel (`PeriodicTimer`) |
| Dispatcher marshal for UI update | View code-behind (or ViewModel with injected dispatcher) |
| Named element access (`x:Name`) | Only for `InitializeComponent()` and event wireup |
| Brush/resource caching | View static field |
| Service DI | ViewModel constructor, not Page constructor |

### DashboardPage

The DashboardPage code-behind violations this section used to list (event-rate calculation,
`DispatcherTimer`, direct element writes) were extracted into its view model; the code-behind now
only wires navigation. Treat any reintroduction of those patterns as a review finding.

### ViewModel Extraction Pattern

```csharp
// BEFORE (code-behind violation)
private void OnLiveStatusReceived(CollectorStatus status)
{
    var rate = (status.Published - _previousPublished) / _refreshInterval.TotalSeconds;
    PublishedCount.Text = FormatNumber(status.Published);
    EventRateLabel.Text = $"{rate:F1}/s";
    _previousPublished = status.Published;
}

// AFTER (ViewModel)
public class DashboardViewModel : BindableBase
{
    private long _previousPublished;
    private string _publishedCount = "0";
    private string _eventRate = "0.0/s";

    public string PublishedCount
    {
        get => _publishedCount;
        private set => SetProperty(ref _publishedCount, value);
    }

    public string EventRate
    {
        get => _eventRate;
        private set => SetProperty(ref _eventRate, value);
    }

    public void UpdateStatus(CollectorStatus status, double elapsedSeconds)
    {
        var rate = (status.Published - _previousPublished) / elapsedSeconds;
        PublishedCount = FormatNumber(status.Published);
        EventRate = $"{rate:F1}/s";
        _previousPublished = status.Published;
    }
}
```

---

## 7. Provider & Backfill Architecture

### Provider Implementation Pattern

All providers implement `IMarketDataClient` from the `ProviderSdk` project. Key requirements:

```csharp
public sealed class AlpacaMarketDataClient : IMarketDataClient
{
    // Must handle reconnection on WebSocket disconnect
    // Must respect CancellationToken in all async methods
    // Must use ProviderRateLimitTracker for API throttling
    // DisposeAsync must: cancel CTS, flush, dispose WebSocket/HTTP clients
}
```

### Backfill Architecture

```
BackfillCoordinator (src/Meridian.Application/Backfill/)
    │
    ├── ProviderPriority config (appsettings.json)
    │   e.g., ["alpaca", "polygon", "tiingo", "yahoo"]
    │
    ├── For each symbol + date range:
    │   ├── Try provider[0] → success? → write to storage
    │   ├── Catch transient error → try provider[1]
    │   ├── ... continue through failover chain
    │   └── All failed → log error, skip symbol
    │
    ├── Rate limit tracking per provider
    │   ├── Alpaca: 200/min
    │   ├── Polygon: varies by plan
    │   ├── Tiingo: 500/hour
    │   ├── Yahoo Finance: unofficial (be conservative)
    │   ├── Finnhub: 60/min
    │   └── Alpha Vantage: 5/min
    │
    └── Progress reporting via /api/backfill/* endpoints
```

### Hot Config Reload

The project supports `--watch-config` for live configuration changes:
- Symbol subscriptions can be added/removed without restart
- Use `IOptionsMonitor<T>` for settings that change at runtime
- `IOptions<T>` is cached at startup — only use for truly static settings

---

## 8. F# Domain Models

`Meridian.FSharp` contains F# files with type-safe domain representations:

**Key interop rules for C# consumers:**
- F# `option<T>` becomes `FSharpOption<T>` in C# — use `FSharpOption.get_IsSome()` / `FSharpOption.get_Value()`, not null checks
- F# discriminated unions require pattern matching via the generated `Is*` properties and `Item` fields
- F# record types are immutable — `with` expressions create new instances, don't try property assignment from C#
- Nullable reference type annotations matter at the boundary — add `[AllowNull]` where needed

---

## 9. Testing Architecture

### Test Organization

Tests are organized as one xUnit project per area under `tests/`, with subject folders inside each
project (for example `tests/Meridian.Tests/Ledger/`, `tests/Meridian.Tests/Execution/`,
`tests/Meridian.Tests/Ui/`). PostgreSQL-backed tests use the `*DatabaseFact` attributes and skip
when Docker is unavailable; real-provider sandbox tests are opt-in through environment variables.
See [`docs/ai/claude/CLAUDE.testing.md`](../../../../docs/ai/claude/CLAUDE.testing.md) for the
current roster and conventions.

### Test Conventions
- Framework: xUnit (C#), expecto or xUnit (F#)
- Naming: `MethodUnderTest_Scenario_ExpectedBehavior`
- Structure: Arrange-Act-Assert
- Async: `async Task` (never `async void`)
- Cancellation: Tests should pass `CancellationToken` with timeout
- Mocking: Prefer simple test doubles for project interfaces; mocking frameworks for external dependencies
- Pipeline tests: Use deterministic scheduling, not `Task.Delay`
- Disposables: Always `using` / `await using` for test subjects implementing `IDisposable` / `IAsyncDisposable`

---

## 10. Naming & Coding Conventions

### General Rules

| Rule | Example |
|---|---|
| Async methods end with `Async` | `LoadDataAsync`, `StopCollectorAsync` |
| CancellationToken param name | `ct` (short form) or `cancellationToken` |
| Private fields | `_fieldName` |
| Interfaces | `IMarketDataClient` |
| Structured logging | `_logger.LogInformation("Published {Count} events", count)` |
| No string interpolation in logs | ~~`_logger.LogInformation($"Published {count}")`~~ |
| Use custom exceptions | A `MeridianException` subtype from `src/Meridian.Core/Exceptions/` (for example `throw new StorageException(...)`), not `throw new Exception(...)` |
| Prefer `Span<T>` / `Memory<T>` | For buffer slicing and parsing |
| JSON source generators | `[JsonSerializable(typeof(T))]` — no reflection serialization |
| Hot reload settings | `IOptionsMonitor<T>` for runtime-changeable settings |
| WinRT / UWP | UWP was removed. Flag any `Windows.*` WinRT namespace or `#if WINDOWS_UWP` block |

### Domain Model Naming (Financial Instrument / Security Master Layer)

> **Full spec:** [`CLAUDE.domain-naming.md`](../../../../docs/ai/claude/CLAUDE.domain-naming.md)
> Apply when reviewing any code in `Meridian.FSharp`, `Meridian.Contracts` (domain sub-namespace),
> or `Meridian.Application.SecurityMaster`.

**Flag as WARNING in code reviews:**

| Violation | Correct Form |
|---|---|
| Identifier type NOT ending in `Id` | `SecurityId`, `CorpActId`, `OptChainId` |
| Definition record NOT ending in `Def` (new types) | `BondDef`, `EquityDef`, `OptDef` |
| Trait record NOT ending in `Tr` (new types) | `OwnTr`, `IncTr`, `ConvTr`, `RedTr` |
| Link record NOT ending in `Lnk` (new types) | `SecIssLnk`, `SecExchLnk` |
| Boolean field without `Is`/`Has` prefix | `IsCallable`, `HasVoting`, `IsPrimary` |
| Decorative suffixes: `Data`, `Info`, `Model`, `Record`, `Object` | Remove decoration — use plain noun |
| `Manager`, `Container`, `Processor` on aggregate types | Use noun that describes the structure |
| `Db`, `Api`, `Json`, `Ef` prefix on core domain types | Move prefix to adapter class in infrastructure layer |
| Mixing `Date` and `Dt` suffixes in same layer | Prefer `Dt` in new F# code |
| Parallel abbreviation (`SecId` beside `SecurityId`) | Establish one root and use it everywhere |

**Do NOT flag** (these are established Meridian vocabulary, not violations):
- `SecurityId` — full-word form is the established name; `SecId` would be the deviation
- `AssetClass` — correct (not `AssetCls`)
- `AssetFamily` — correct (not `AssetFam`)
- `IdentifierKind` — correct (uses `Kind` suffix)
- `SecurityTermModules` — container record (keep as is)
- Existing `MaturityTerms`, `CouponTerms`, etc. — sub-records within term containers (keep)

---

## 11. ADR Quick Reference

| ADR | Decision |
|---|---|
| ADR-001 | Provider abstraction via `IMarketDataClient` and `IHistoricalDataProvider` interfaces |
| ADR-004 | Async streaming via `IAsyncEnumerable<T>` for all market data feeds |
| ADR-006 | Domain events: sealed record wrapper with static factories |
| ADR-007 | WAL + pipeline durability: flush the WAL before sink writes; `AtomicFileWriter` for all sink writes |
| ADR-013 | Use bounded channels with the appropriate full mode from `EventPipelinePolicy` |
| ADR-014 | JSON serialization uses source generators (`[JsonSerializable]` on `MarketDataJsonContext`) — no reflection |
| ADR-017 | Modular operational monolith: one deployable host with explicit module boundaries |
| ADR-021 | Verified operation outcomes and case history |

ADR-001 to ADR-016 live in `docs/adr/historical/`; ADR-017 onward in `docs/adr/`. The historical
numbering has gaps (only eleven of the first sixteen records are kept), so read the record before
citing it in a finding. `check-ai-inventory.py` fails on a cited number that has no record.

---

## 12. Storage & Pipeline Integrity Rules

This section covers correctness invariants that the Storage & Pipeline Integrity lens (Lens 7) enforces.

### Write Safety — AtomicFileWriter

All `IStorageSink` implementations MUST route file writes through `AtomicFileWriter`:

```csharp
// WRONG — direct write produces partial JSONL on crash
await using var fs = new FileStream(path, FileMode.Append);
await JsonSerializer.SerializeAsync(fs, evt, ctx);

// CORRECT — AtomicFileWriter writes to temp then renames
await _atomicWriter.WriteAsync(path, async stream =>
    await JsonSerializer.SerializeAsync(stream, evt, MarketDataJsonContext.Default.MarketEvent, ct));
```

### WAL Write Ordering

A successful publish admits an event to the in-memory queue. A crash before the
consumer flushes the WAL can lose queued events. In `EventPipeline`, check that
the consumer validates and reserves the batch, appends and flushes the WAL,
appends and flushes the sink, commits and flushes deduplication state, then
commits the WAL. Recovery can replay an event after the sink flush and before
the deduplication commit.

### Shutdown Flush Ordering

On `DisposeAsync`, the correct order is:

```csharp
public async ValueTask DisposeAsync()
{
    _cts.Cancel();                          // 1. signal stop
    _channel.Writer.Complete();             // 2. no more writes
    await _flushLoop;                       // 3. drain remaining events
    await _sink.FlushAsync(CancellationToken.None); // 4. flush sink
    await _wal.FlushAsync(CancellationToken.None);  // 5. flush WAL
    await _wal.DisposeAsync();              // 6. close WAL
    await _sink.DisposeAsync();             // 7. close sink
}
```

Skipping step 4 or 5 causes in-flight event loss on graceful shutdown.

### IFlushable Contract

All `IStorageSink` implementations must implement `IFlushable` (from `src/Meridian.Core/Services/IFlushable.cs`):

```csharp
public interface IFlushable
{
    Task FlushAsync(CancellationToken ct = default);
}
```

On shutdown, `RuntimeShutdownSequence` runs `EventPipelineShutdownParticipant`, which completes the pipeline and calls `EventPipeline.FlushAsync`; that drains the channel and then flushes the sink. Do not register a sink as a separate shutdown participant (ADR-020).

### Storage Sink Registration

Sinks must be decorated with `[StorageSink]` for auto-discovery:

```csharp
[StorageSink("jsonl", description: "JSONL line-per-event storage")]
public sealed class JsonlStorageSink : IStorageSink, IFlushable { ... }
```

Without this attribute, `StorageSinkRegistry` will not discover the sink in DI.
