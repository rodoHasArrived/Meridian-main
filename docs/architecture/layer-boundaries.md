# Layer Boundary Rules

This document defines the allowed dependency directions between layer assemblies.
Project references determine compile-time visibility; architecture tests enforce the
covered dependency rules. A successful build alone does not prove these boundaries.

## Dependency Graph

Arrows read "references". Each line lists the project's direct `ProjectReference` items; the lower
foundation is complete, and the upper layers name only the edges that matter for boundaries (the
`.csproj` files are authoritative). Re-derived from the project files on 2026-12-08.

```
Meridian.Contracts          (no project dependencies)
Meridian.Contracts.Workflows  →  Contracts (accounting, reporting, application and UI only)
       ↑
Meridian.ProviderSdk   →  Contracts
       ↑
Meridian.Domain        →  Contracts, ProviderSdk
       ↑
Meridian.Core          →  Contracts, Domain, ProviderSdk
       ↑                   (cross-cutting: logging, serialization, exceptions, pipeline policy)
       ├──────────────────────────────┐
Meridian.Storage                 Meridian.Infrastructure
  →  Contracts, Core, Domain,        →  Contracts, Core, Domain, ProviderSdk,
     ProviderSdk                        Execution.Sdk, IbApi.SmokeStub
       ↑                              ↑   (Infrastructure does not reference Storage)
       └──────────────┬───────────────┘
                      ↑
Meridian.Application   →  Infrastructure, Storage, Storage.Accounting, Core, Domain, Contracts,
                          ProviderSdk, FinancialOperations, DataIntegration, Ledger, Instruments,
                          Identity, Entities, PortfolioRecords, ReferenceData, Workflow, Platform,
                          FSharp, FSharp.Ledger, FSharp.DirectLending.Aggregates
                          (no Execution, Risk, Strategies, Backtesting, Reporting or UI project)
                      ↑
Meridian.Ui.Shared     →  Application plus the domain projects it projects (Execution, Risk,
                          Strategies, Backtesting, QuantScript, Reporting, Reporting.ReadModels,
                          Ledger, FinancialOperations, Audit, Documents, Identity, …)
                      ↑
Meridian.Ui.Services   →  Ui.Shared, Contracts, Infrastructure, Platform, Reporting, Storage
                      ↑
        ┌─────────────┴──────────────────────┐
Meridian (Host/Exe)                     Meridian.Wpf (net10.0-windows)
  →  Ui.Shared, Ui.Services,              →  Ui.Services, Ui.Shared, Contracts, Infrastructure,
     Application, Infrastructure,            Storage, Storage.Accounting, Identity, Reporting,
     Storage, Audit, Backtesting,            Strategies, Backtesting, QuantScript,
     QuantScript(.Worker), Identity, …       QuantScript.Worker, Platform, Workflow

Meridian.Mcp (Exe)     →  Core only (reads the host over HTTP)
```

`src/Meridian.Ui/` is a folder, not a .NET project: it holds the npm/Vite browser workstation in
`dashboard/`, whose built bundle in `wwwroot/workstation/` is served by the `src/Meridian` host.

## Forbidden Dependencies

| From Assembly        | Must NOT Reference          | Reason                                    |
|---------------------|-----------------------------|-------------------------------------------|
| **Domain**          | Application, Infrastructure, Storage, Core | Pure business logic, no external deps |
| **Core**            | Application, Infrastructure, Storage       | Shared utilities only                 |
| **Infrastructure**  | Application, Storage                       | No upward deps, no peer deps         |
| **Storage**         | Application, Infrastructure, Ledger, Reporting | Durable primitives; business adapters compose them in Storage.Accounting |
| **Application**     | Meridian host, Ui.Shared, Ui.Services, Wpf | Hosts call application services       |
| **Ui.Services**     | Wpf host types                             | Must stay platform-neutral            |
| **Ui.Shared**       | WPF-only APIs, Ui.Services                 | Must stay web-host-agnostic           |
| **Ui / Wpf hosts**  | Each other                                 | No host-to-host references            |
| **Contracts**       | UI or application hosts                    | Pure contract layer                   |

## Enforcement Mechanisms

1. **Compile-time visibility**: Removing a `<ProjectReference>` prevents consumers from
   using types supplied only by that assembly. Adding a forbidden reference can still build;
   the compiler does not know this dependency policy.

2. **Compiled-type checks**: `tests/Meridian.Tests/Architecture/LayerBoundaryTests.cs`
   checks the existing assembly/type rules. Such checks do not detect unused project references.

3. **Evaluated project graph**: `Infrastructure_ShouldNot_Reference_Storage_DirectlyOrTransitively`
   in `LayerBoundaryTests` evaluates MSBuild's actual `ProjectReference` items for Debug and
   Release, including imports, properties and conditions, then traverses the dependency closure.
   Each child inherits the effective reference-specific global properties, including overrides
   and removals, including `_GlobalPropertiesToRemoveFromProjectReferences`. For projects
   importing `PrepareProjectReferences`, inspection runs that target and reads its prepared
   `_MSBuildProjectReferenceExistent` items so negotiated framework/platform metadata is included.
   Distinct declared contexts unmatched to prepared metadata are retained, including same-path references.
   Reference-specific `ToolsVersion` is part of context identity and is forwarded to child MSBuild.
   Unsupported toolsets fail closed, including when the same path also has a valid toolset context.
   Bare projects without that target retain evaluation-only inspection. Neither route restores
   or compiles projects. Residual MSBuild escapes are preserved as literal property values, matching the
   [MSBuild task parser](https://source.dot.net/Microsoft.Build/parent/Shared/PropertyParser.cs.html)
   and the task oracle for `Marker=west%253Beast=1`, and escaped for command-line forwarding. Traversal distinguishes the same project under different contexts,
   with fail-closed budgets of 32 contexts per project and 1,024 overall; exceeding a budget
   reports the project chain and possible non-stabilizing cycle rather than passing the gate.
   A direct edge or any intermediate path from Infrastructure to Storage fails with its chain.
   `ProjectReferenceGraphTests` includes source-free negative fixtures, including an unused
   `ReferenceOutputAssembly="false"` edge, an indirect path, a conditional imported edge and
   a transitive edge enabled by `AdditionalProperties` on its parent reference.
   These tests require the repository checkout and .NET SDK; they do not compile fixture types.

4. **CI gate**: The maintained .NET test lane executes the architecture tests. Run the scoped
   check with `dotnet test tests/Meridian.Tests/Meridian.Tests.csproj -c Release --filter
   "FullyQualifiedName~LayerBoundaryTests|FullyQualifiedName~ProjectReferenceGraphTests"`.
   This bounded PRD-108 check covers Infrastructure's Storage dependency. The remaining
   module classifications and forbidden-edge coverage are still open in the
   [implementation backlog](../product/implementation-todo-list.md).

The [modularity baseline](modularity-baseline.md#f3--architecture-checks) documents the
Debug and Release cycle and UI checks, the application features protected from vendor
imports, the exact remaining exceptions and how to run the negative fixtures.

## PRD-108 Infrastructure-to-Storage correction

The pre-correction inventory found nine Infrastructure files using concrete Storage types:

| Infrastructure consumer | Prior Storage dependency | Lower-level seam |
| --- | --- | --- |
| `Adapters/Core/Backfill/BackfillJobManager.cs` | `AtomicFileWriter.WriteAsync` | `Core.IO.IAtomicFileWriter` |
| `Adapters/Core/Backfill/BackfillWorkerService.cs` | `AtomicFileWriter`, `JsonlStoragePolicy`, `StorageOptions` | `ProviderSdk/Backfill/IBackfillBarWriter` |
| `Etl/LocalFileSourceReader.cs`, `Etl/SftpFileSourceReader.cs` | `EtlStagingStore` | `Contracts.Etl.IEtlStagingStore` |
| `Adapters/Alpaca/AlpacaTradeUpdatesClient.cs` | `AtomicFileWriter.Write` for the file cursor | `Core.IO.IAtomicFileWriter` |
| `Adapters/Plaid/FilePlaidConnectionRepository.cs` | Atomic byte writes and line append | `Core.IO.IAtomicFileWriter` |
| `Reconciliation/BrokerStatementInfrastructure.cs`, `Reconciliation/ReconciliationCaseInfrastructure.cs`, `Reconciliation/StatementDurabilityInfrastructure.cs` | Atomic writes, line append and directory sync | `Core.IO.IAtomicFileWriter` |

Only the required persistence interfaces live in lower modules. The provider-facing bar writer
uses the existing ProviderSdk granularity and Contracts historical-bar types. Storage keeps
`AtomicFileWriter` (including its durability and security-metadata handling), its thin injected
adapter, `EtlStagingStore`, and `JsonlBackfillBarWriter` with the existing JSONL policy.
Application/host composition supplies these concrete implementations; Infrastructure has no
Storage project reference, fallback construction, or intermediate project path to Storage.
Existing provider/reconciliation store implementations remain in place and consume the port.

This slice does not close PRD-108: Execution, Backtesting, QuantScript and Strategies dependency
corrections, plus full module-kind classification and project-reference rule coverage, remain open.

## Examples

### Allowed: Application using Infrastructure

```csharp
// In Meridian.Application/Services/SomeService.cs
using Meridian.Infrastructure.Providers; // ✅ OK — Application may reference Infrastructure
```

### Forbidden: Infrastructure using Application

```csharp
// In Meridian.Infrastructure/Adapters/SomeProvider.cs
using Meridian.Application.Services; // ❌ COMPILE ERROR — Infrastructure cannot reference Application
```

The compiler enforces this because `Meridian.Infrastructure.csproj` does not have a `<ProjectReference>` to `Meridian.Application`.

### Forbidden: Domain using Core

```csharp
// In Meridian.Domain/Collectors/TradeDataCollector.cs
using Meridian.Core.Logging; // ❌ FORBIDDEN — Domain must remain pure business logic
```

Domain uses only `Contracts` and `ProviderSdk`. If Domain needs a utility from Core, the utility should be moved to Contracts or an interface defined in ProviderSdk.

### Common Pattern: Extracting Shared Types

When Infrastructure and Storage both need the same type, define it in Contracts or Core:

```
❌ Bad: Infrastructure.Providers.SomeSharedModel → Storage cannot see it
✅ Good: Contracts.Domain.Models.SomeSharedModel → Both can reference it
```

## Adding a New Layer Dependency

If a new cross-layer dependency is needed:

1. Check this document to see if it is allowed.
2. If it creates a **circular dependency**, extract the shared type to `Core` or `Contracts`.
3. Update the `.csproj` `<ProjectReference>` entries.
4. Update this document.
5. Verify with `dotnet build -c Release`.
6. Run the relevant architecture tests as well as the build. Extend their project-reference
   coverage for a new rule; do not assume an ordinary build rejects forbidden edges.

## BannedReferences.txt

The `Meridian.Domain` project includes a `BannedReferences.txt` file that explicitly lists assemblies that Domain must never reference. This provides an additional safety net beyond project references.

## UI Layer Dependency Rules

The UI-facing projects follow one dependency direction. `Ui.Shared` is the shared workstation seam
that both clients consume, so it sits below them:

* **`Meridian.Ui.Shared`** – shared workstation seam: endpoint mapping, host wiring, read models,
  workflow services, and route constants for both workstations. May reference `Application`,
  `Contracts`, and the domain/service projects it projects (for example Reporting, Execution, Risk,
  Storage). Must not reference `Ui.Services`, `Wpf`, `Ui`, or any WPF-only API, and must stay
  host-agnostic.
* **`Meridian.Ui.Services`** – cross-feature shared UI services (API client, fixture data,
  validation). May reference `Ui.Shared`, `Contracts`, and platform-neutral service projects. Must
  not reference `Wpf`.
* **`src/Meridian.Ui/`** – not a .NET project. It holds the browser workstation source (`dashboard/`)
  and its built assets (`wwwroot/workstation/`), which the `src/Meridian` host serves. No C#
  application logic lives here.
* **`Meridian.Wpf`** – Windows desktop host with XAML views and WPF services. References
  `Ui.Services`, `Ui.Shared` (shared services, read models, workflows, and `UiApiRoutes` constants),
  `Contracts`, and the service projects it hosts in-process (Infrastructure, Storage,
  Storage.Accounting, Identity, Reporting, Strategies, Backtesting, QuantScript and its worker,
  Platform, Workflow). Must not re-host `Ui.Shared` endpoint mapping; new parity surfaces consume
  the local API seam or shared services instead of forking product state.

MSBuild's cycle rejection and the `net10.0-windows` target of `Wpf` already enforce the
"must not reference" direction above (`Ui.Shared` cannot reference its own consumers, and
`net10.0` projects cannot reference the Windows-only host). `ReportingReadModelBoundaryTests`
additionally keeps `Meridian.Reporting.ReadModels` free of every UI project.

See [Desktop & UI Layer Architecture](desktop-layers.md) for a detailed diagram and communication flow.

---

**Version:** 1.7.0
**Last Updated:** 2026-11-13
**Audience:** Contributors and AI assistants working on project architecture and dependency management.

## Accounting persistence and risk contracts

`Meridian.Storage.Accounting` is the composition adapter for business PostgreSQL stores. It may
reference Storage, Ledger and Reporting; Storage cannot reference it. `Meridian.Risk` consumes
Execution.Sdk authorities rather than the concrete Execution runtime. `Meridian.Execution`
references Risk to compose the enforced pre-trade rules (`PreTradeRisk/AddPreTradeRiskRules`);
because Risk reaches only Execution.Sdk, that edge cannot cycle. Ui.Shared now only supplies
the seams: the threshold source (`IPreTradeRiskLimits`), the position source
(`IExposurePositionSource`), the broker exposure source (`IBrokerageExposureSource`, required
whenever the gateway is a brokerage gateway; without it every order is blocked), and the daily
loss inputs (`IDailyPnlSource`, `DailyLossLimitOptions`). Reconciliation adapters are owned by
DataIntegration, allowing FinancialOperations and Strategies to avoid a provider-adapter
dependency. [Review boundary extractions](review-boundary-extractions.md) records source/assembly
compatibility and focused test ownership.
