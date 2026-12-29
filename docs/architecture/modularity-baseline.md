# Modularity baseline for five Meridian workflows

**Status:** Active
**Owner:** Core Team
**Reviewed:** 2026-12-26

Phase 0 (F1–F3) · Measured at `2fde9d3f911081dae78ee075598feb839a82ec45` with .NET SDK 10.0.100 on Linux x64.

Use these traces to compare the cost and behavior of a change before extracting a module.
They describe the revision above. The [module map](module-map.md) and
[layer boundaries](layer-boundaries.md) own the ongoing architecture rules.
A difference in current behavior is worth recording even when the next change will fix it.

The [Phase 1 registration comparison](modularity-registration.md) records the new
shared-action behavior and exact-version lookup. The original observations below
remain the baseline for the migration. The [domain guide](modularity-domain.md) records the
mandatory reconciliation checks, conditional conflict writer and the refresh adapter.
The [migration results](modularity-migration.md) compare edit surfaces, retained records,
client behavior and size limits. The live exception table below excludes the
retired `SecurityMasterService` import.

## F1 · Where to make a change

Project names below omit `Meridian.`. Paths after the project name are relative to that
project under [src](../../src). The five DTO files below compile into **Contracts**.
Check [WorkflowContractSources.props](../../src/Meridian.Contracts/WorkflowContractSources.props)
before assuming this from the directory alone. For example, `Api/UiApiRoutes.cs` compiles
into **Contracts.Workflows**. The shared HTTP host registers workstation services through
[WorkstationServiceCollectionExtensions](../../src/Meridian.Ui.Shared/Services/WorkstationServiceCollectionExtensions.cs).
[StorageFeatureRegistration](../../src/Meridian.Application/Composition/Features/StorageFeatureRegistration.cs)
selects the Security Master and bond store implementations.

### Workflow action · Validate evidence

- **Entry and contract.** `GET /api/workstation/workflows` and
  `GET /api/workstation/extensibility/catalog` consume `WorkflowActionDto` from
  `Workstation/WorkflowLibraryDtos.cs`. **Ui.Shared** defines `IWorkflowDefinitionProvider`
  and `IWorkflowActionCatalog`. Its `AddWorkflowLibrary` registers the built-in provider,
  registry and library service. `AddExtensibilityCatalog` registers the metadata provider.
- **Decision and edit sites.** [BuiltInWorkflowDefinitionProvider](../../src/Meridian.Ui.Shared/Workflows/BuiltInWorkflowDefinitionProvider.cs)
  repeats `workflow.evidence.validate` in four workflows. After sorting by workspace and title,
  [WorkflowRegistry](../../src/Meridian.Ui.Shared/Workflows/WorkflowRegistry.cs) keeps the last
  occurrence of an action ID. [WorkflowExtensibilityCatalogProvider](../../src/Meridian.Ui.Shared/Extensibility/WorkflowExtensibilityCatalogProvider.cs)
  keeps the first. Changing a shared action requires checking all four memberships and both
  consumers. The duplicate fixture makes this disagreement visible with different labels.
- **Persistence.** Both reads are in memory. They neither launch an action nor save a preset.
  The separate workflow preset store owns user selections.

### Strategy version · Covered call

- **Entry and contract.** `POST /api/workstation/strategy/engine/validate-run` accepts
  the **Ui.Shared** envelope `StrategyEngineValidateRunRequest(RunRequest, DataAvailability)`.
  It wraps `StrategyEngineRunRequest` from `StrategyEngine/StrategyEngineContracts.cs`.
  **Ui.Shared** registers the registry and validator and calls the validator from
  `Endpoints/WorkstationEndpoints.Strategy.cs`.
- **Decision and edit sites.** In **Strategies**, [StrategyEngineRegistry](../../src/Meridian.Strategies/Services/StrategyEngineRegistry.cs)
  lists covered call, SMA and Designer definitions. A new built-in definition currently
  needs a factory and an entry in `GetDefinitions`. [StrategyEngineValidationService](../../src/Meridian.Strategies/Services/StrategyEngineValidationService.cs)
  requires an exact ID/version pair for a run. An unavailable version produces
  `strategy-definition-missing` and HTTP 400. Unversioned discovery is a different operation.
- **Persistence.** Validation returns evidence. It cannot start, retain or promote a run.

### Bank break · Missing transaction coverage

- **Entry and contract.** `POST /api/workstation/reconciliation/runs` passes a scoped
  `ReconciliationRunRequest` from `Workstation/ReconciliationDtos.cs` to **Strategies**'
  `IReconciliationRunService`. **Ui.Shared** registers the source adapters, projection,
  run service and file repository. **Wpf** also wires the service in `Features/Strategy/StrategyFeatureModule.cs`.
- **Decision and edit sites.** [ReconciliationProjectionService](../../src/Meridian.Strategies/Services/ReconciliationProjectionService.cs)
  distinguishes an empty population (no bank check) from a void-only population with a
  ledger (`bank-coverage-missing`). **FSharp.Ledger** evaluates the checks via
  `LedgerInterop.ReconcilePortfolioLedgerChecks`. [ReconciliationRunService](../../src/Meridian.Strategies/Services/ReconciliationRunService.cs)
  counts bank breaks by ID and derives scope by prefix. A new check must address both
  classification and scope in addition to producing the check.
- **Persistence.** `IReconciliationRunRepository.SaveWithFirstObservationContinuityAsync`
  retains the result, including an observed break. This is an authorized history write.
  The fixture uses a fresh in-memory repository and checks the retained result.

### Security Master · Bulk conflict resolution

- **Entry and contract.** `POST /api/workstation/security-master/conflicts/bulk-resolve`
  requires `ModifySecurityMaster`. The request and result live in
  `Workstation/SecurityMasterTrustWorkbenchDtos.cs`. **Application** defines
  `ISecurityMasterWorkbenchQueryService`. **Ui.Shared** binds it to
  `SecurityMasterWorkbenchQueryService` in `Services/WorkstationServiceCollectionExtensions.cs`
  and calls it from the Security Master read routes. The [current route](../../src/Meridian.Ui.Shared/Endpoints/SecurityMasterWorkstationEndpoints.Records.cs)
  passes the request to the [bulk command](../../src/Meridian.Application/SecurityMaster/SecurityMasterBulkConflictCommand.cs).
- **Decision and edit sites.** At baseline, trust preview and bulk resolution both
  called `AssessConflict` in `SecurityMasterWorkbenchQueryService.Conflicts.cs`.
  Both now use [SecurityMasterConflictAssessmentPolicy](../../src/Meridian.Application/SecurityMaster/SecurityMasterConflictAssessmentPolicy.cs).
  A change to automatic eligibility must account for winning source, open state and
  scoped impact. The fixture's nonblank `BRK-B` and `MSFT` values produce
  `PreserveWinner`. Bulk resolution skips this ID with the current message
  `Impact severity is None.` and leaves the conflict open.
- **Persistence.** At baseline the workbench called `ISecurityMasterConflictService.ResolveAsync`
  for eligible IDs. The command now calls `ResolveAssessedAsync` with the assessed
  conflict. A changed row cannot be resolved using an earlier assessment. Storage
  composition selects `PostgresSecurityMasterConflictService` when configured and a
  null fallback otherwise. The test records the ordered writes at this boundary.

### Bond · Reference projection

- **Entry and contract.** `GET /api/reference-data/bonds/{securityId}` consumes
  `FixedIncome/BondReferenceDtos.cs` through **Instruments**' `IBondReferenceService`.
  **Ui.Shared**'s `Endpoints/BondReferenceEndpoints.cs` passes an explicit as-of date
  when supplied and returns 404 for a missing result.
- **Decision and edit sites.** **Application** registers [BondProjectionService](../../src/Meridian.Instruments/FixedIncome/BondProjectionService.cs)
  and the projection store. [InstrumentProjectionServiceBase](../../src/Meridian.Instruments/InstrumentProjectionServiceBase.cs)
  verifies the canonical asset class before loading a bond row. The mapper interprets
  current retained terms on the requested date. An additional instrument therefore touches
  the service, store binding and composition as well as its contract.
- **Persistence.** Read-only through **Storage**'s `ISecurityMasterStore` and
  `IBondReferenceProjectionStore` (`PostgresBondReferenceProjectionStore` when configured).
  A non-bond must never reach the bond store. The reference service has a null fallback.

## F2 · Regression fixtures

| Trace | Regression entry point | Comparison |
|---|---|---|
| Workflow | [CoreExtensibilityContractsTests](../../tests/Meridian.Tests/Contracts/CoreExtensibilityContractsTests.cs) | Membership order, duplicate ID and both consumers |
| Strategy | [StrategyEngineValidationServiceTests](../../tests/Meridian.Tests/Strategies/StrategyEngineValidationServiceTests.cs) | Requested version, evidence, source references and findings |
| Bank | [ReconciliationRunServiceTests](../../tests/Meridian.Tests/Application/ReconciliationRunServiceTests.cs) | Amounts, logical identity, entity, observation time and retained breaks |
| Security Master | [WorkstationEndpointsTests.SecurityMaster](../../tests/Meridian.Tests/Ui/WorkstationEndpointsTests.SecurityMaster.cs) | Permission, order, skip reason and actual write requests |
| Bond | [BondProjectionServiceTests](../../tests/Meridian.Tests/FixedIncome/BondProjectionServiceTests.cs) | Class gate, security ID, version, lifecycle, principal and coupon |

The seven cases use synthetic inputs. Compare the same expected values in two separate
test processes. In addition, strategy validation reverses data availability order and
reconciliation replays the same transactions in a fresh store. Both compare ordered results.
The bond test compares the fixed clock to an explicit as-of date of 2030-01-01.

Three volatile fields are outside the comparison. The workflow check selects actions and
memberships, omitting `WorkflowLibraryDto.GeneratedAt`. Evidence excludes `CapturedAt`.
Reconciliation excludes `Summary.ReconciliationRunId` between independent runs, after
checking it against the retained ID within each run. The logical break identity, tenant
and company access, bank entity, first observation and strategy input hashes remain checked.

The workflow and validation fixtures have no writer. A different company cannot read the
bank source or retain a reconciliation run. For the owner, an empty feed emits no bank
result and a void-only feed retains one missing-coverage break. A read-only operator
receives HTTP 403 with no conflict writes. The authorized request skips the ineligible
conflict and resolves each eligible ID once in request order. An equity lookup reads only
the canonical security and never calls the bond store.

From a clean checkout with the pinned SDK, run the following in Bash at the repository root.

```bash
set -e
project=tests/Meridian.Tests/Meridian.Tests.csproj
dotnet restore "$project"
for config in Debug Release; do
  dotnet build "$project" --no-restore -c "$config"
  for run in 1 2; do
    dotnet test "$project" --no-build -c "$config" --filter 'Category=ModularityBaseline'
  done
done
```

## F3 · Architecture checks

[ModuleMapDependencyDirectionTests](../../tests/Meridian.Tests/Architecture/ModuleMapDependencyDirectionTests.cs)
evaluates every source project in Debug and Release. Returning to any project on the
current path with the same effective properties and toolset is a cycle. This includes
cycles enabled only by properties passed to a child. Only `Meridian`,
`Meridian.Ui.Shared`, `Meridian.Ui.Services` and `Meridian.Wpf`
may reach those four projects. The scan prepares project references without resolving
package assets so it also works for projects outside the test restore.
[LayerBoundaryTests](../../tests/Meridian.Tests/Architecture/LayerBoundaryTests.cs)
checks the compiled Application, Strategies, FinancialOperations and Instruments
assemblies for references to those binaries, including the Windows assembly
`Meridian.Desktop`. Workstation.Abstractions remains available to both sides.

[ProjectReferenceGraphTests](../../tests/Meridian.Tests/Architecture/ProjectReferenceGraphTests.cs)
creates temporary source-free projects. An imported, configuration-specific reference
from Application through an intermediate project to a UI adapter must fail even with
`ReferenceOutputAssembly="false"`. Adding the reverse edge must then report the cycle.
The reverse edge alone is allowed. A separate fixture checks an inherited property
that activates a cycle between two descendants.

[BusinessAdapterBoundaryTests](../../tests/Meridian.Tests/Architecture/BusinessAdapterBoundaryTests.cs)
uses evaluated C# files, compilation symbols and global imports. It checks Instruments,
Strategies, FinancialOperations, the Application project root and its Accounting,
DirectLending, EntityMaster, FixedIncome, FundStructure, Reconciliation and
SecurityMaster features. Composition can
wire concrete providers. A global import affects every feature, so it is checked throughout
Application. Shared `Meridian.Infrastructure.Adapters.Core` contracts and their nested
namespaces are allowed. The detector covers aliases, relative names, static imports,
fully qualified references and unused directives.

The following ordinary namespace imports are the complete set of exceptions under
[`src/Meridian.Application/SecurityMaster`](../../src/Meridian.Application/SecurityMaster).
The test compares exact file and directive pairs, including multiplicity. Remove an entry
when the import disappears. Moving it, making it global or adding a different import fails.

| File | Namespace after `Meridian.Infrastructure.Adapters.` | When to remove |
|---|---|---|
| [EdgarIngestOrchestrator.cs](../../src/Meridian.Application/SecurityMaster/EdgarIngestOrchestrator.cs) | Edgar | When filer ingestion and fact mapping use an adapter contract |
| [NullSecurityMasterServices.cs](../../src/Meridian.Application/SecurityMaster/NullSecurityMasterServices.cs) | Polygon | When the fallback for the trading parameters backfill can use a provider-independent contract |
| [PolygonAdmission.cs](../../src/Meridian.Application/SecurityMaster/PolygonAdmission.cs) | Polygon | When provider mapping stays inside the adapter |

After the F2 builds, run the boundary checks from the repository root. The negative
fixtures create their own violations. No edits to production projects are needed.

```bash
set -e
filter='FullyQualifiedName~ModuleMapDependencyDirectionTests|FullyQualifiedName~ProjectReferenceGraphTests|FullyQualifiedName~BusinessAdapterBoundaryTests|FullyQualifiedName~LayerBoundaryTests'
for config in Debug Release; do
  dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --no-build -c "$config" --filter "$filter"
done
python build/scripts/ci/check-file-size.py
```

## Direct project dependencies at the baseline

MSBuild evaluated **49** source projects and **212** distinct direct edges in each
of Debug and Release. The two sets were equal and acyclic. The table lists the direct
targets for the host and pilot assemblies, including unused references. No transitive
references are added. On Linux **Wpf** is a stub. Evaluating its Windows condition
separately with `-p:IsWindows=true -p:EnableWindowsTargeting=true` yields 16 direct
references in both configurations. This evaluation does not exercise the Windows runtime.

| Source | Count | Direct targets in both configurations |
|---|---:|---|
| Meridian | 16 | Application, Audit, Backtesting, Connectivity.Fix, Contracts, Core, Domain, Identity, Infrastructure, ProviderSdk, QuantScript, QuantScript.Worker, Storage, Storage.Accounting, Ui.Services, Ui.Shared |
| Application | 22 | Contracts, Contracts.Workflows, Core, DataIntegration, Domain, Entities, FSharp, FSharp.DirectLending.Aggregates, FSharp.Ledger, FSharp.Pricing, FinancialOperations, Identity, Infrastructure, Instruments, Ledger, Platform, PortfolioRecords, ProviderSdk, ReferenceData, Storage, Storage.Accounting, Workflow |
| Contracts | 0 | None |
| Contracts.Workflows | 1 | Contracts |
| FSharp.Ledger | 0 | None |
| Instruments | 8 | Contracts, Core, Domain, FSharp.Pricing, Optimization, ProviderSdk, Storage, Storage.Accounting |
| Storage | 4 | Contracts, Core, Domain, ProviderSdk |
| Strategies | 10 | Backtesting.Sdk, Contracts, Core, Execution, Execution.Sdk, FSharp, FSharp.Ledger, FSharp.Trading, Instruments, ProviderSdk |
| Ui.Shared | 27 | Application, Audit, Backtesting, Backtesting.Sdk, Contracts, Contracts.Workflows, DataIntegration, Documents, Entities, Execution, FSharp, FSharp.Ledger, FinancialOperations, Identity, Instruments, Platform, PortfolioRecords, ProviderSdk, QuantScript, ReferenceData, Reporting, Reporting.ReadModels, Risk, Storage, Storage.Accounting, Strategies, Workstation.Abstractions |
| Ui.Services | 7 | Contracts, Contracts.Workflows, Infrastructure, Platform, Reporting, Storage, Ui.Shared |
| Wpf | 0 | None |

To repeat the count, run this from the repository root after restoring the test project.
The operating system and SDK affect evaluation. The architecture tests also inspect imported
and negotiated references including child property overrides.

```python
import json, subprocess
from graphlib import TopologicalSorter
from pathlib import Path

projects = sorted(p for p in Path('src').glob('*/*.*proj') if p.suffix in ('.csproj', '.fsproj'))
graphs = {}
for config in ('Debug', 'Release'):
    graph = graphs[config] = {}
    for p in projects:
        data = subprocess.check_output(['dotnet', 'msbuild', str(p), '-nologo', '-v:q',
                                        f'-p:Configuration={config}', '-getItem:ProjectReference'])
        refs = json.loads(data)['Items']['ProjectReference']
        graph[p.stem] = {Path(r['FullPath']).stem for r in refs}
    list(TopologicalSorter(graph).static_order())
    print(config, len(graph), sum(map(len, graph.values())))
    for name, targets in graph.items():
        print(name, sorted(targets))
print('Same edges:', graphs['Debug'] == graphs['Release'])
```

## Size and change cost

`python build/scripts/ci/check-file-size.py` measured 46 entries in the
[existing baseline](../../build/config/file-size-baseline.json), 37 above the 2,000-line
threshold, 118,148 current lines and 142,242 capped lines. Of the difference, 1,809
lines are deliberate headroom and 22,285 are reclaimable. No cap changes are needed
for test and documentation additions. Tighten affected caps on actual reductions.

For the next change, compare existing production files edited, new files, registration
edits and test files separately. Do not count a partial-class split as a removed responsibility.
Selected file counts below use `wc -l` on the named .cs files, excluding sibling partials.

| Area | Current edit locations and lines |
|---|---|
| Actions | WorkflowRegistry 137, WorkflowExtensibilityCatalogProvider 200 |
| Strategy | StrategyEngineRegistry 177, StrategyEngineValidationService 407 |
| Bank | ReconciliationProjectionService 282, ReconciliationRunService 620 |
| Conflicts | SecurityMasterWorkbenchQueryService 530, SecurityMasterWorkbenchQueryService.Conflicts 384 |
| Bond | InstrumentProjectionServiceBase 87, BondProjectionService 244 |
| Composition | WorkstationServiceCollectionExtensions 1,987, StorageFeatureRegistration 1,076 |
