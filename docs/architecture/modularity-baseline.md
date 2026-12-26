# Modularity baseline for five Meridian workflows

**Status** · Active reference for Phase 0 (F1–F3)

**Owner** · Engineering

**Measured** · 2026-12-26 at `2fde9d3f911081dae78ee075598feb839a82ec45`, .NET SDK 10.0.100 on Linux x64

Use these traces to compare the cost and behavior of a change before extracting a module.
They describe the revision above. The [module map](module-map.md) and
[layer boundaries](layer-boundaries.md) own the ongoing architecture rules.
A difference in current behavior is worth recording even when the next change will fix it.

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

- **Entry and contract.** `POST /api/workstation/strategy/engine/validate-run` consumes
  `StrategyEngineRunRequest` from `StrategyEngine/StrategyEngineContracts.cs`.
  **Ui.Shared** registers the registry and validator and calls the latter from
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
  `ISecurityMasterWorkbenchQueryService`. **Ui.Shared** registers and consumes it in
  `Endpoints/WorkstationEndpoints.SecurityReadRegistration.cs`.
- **Decision and edit sites.** Both trust preview and [bulk resolution](../../src/Meridian.Ui.Shared/Services/SecurityMasterWorkbenchQueryService.cs)
  use [AssessConflict](../../src/Meridian.Ui.Shared/Services/SecurityMasterWorkbenchQueryService.Conflicts.cs).
  A change to automatic eligibility must account for winning source, open state and
  scoped impact. A differing identifier requiring manual review must stay unresolved.
- **Persistence.** Despite the query interface name, the bulk path calls **Application**'s
  `ISecurityMasterConflictService.ResolveAsync` for eligible IDs. Storage composition selects
  `PostgresSecurityMasterConflictService` when configured and a null fallback otherwise.
  The test records the ordered write requests at this boundary.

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

## Direct project dependencies at the baseline

MSBuild evaluated **49** source projects and **212** distinct direct edges in each
of Debug and Release. The two sets were equal and acyclic. The table lists the direct
targets for the host and pilot assemblies, including unused references. No transitive
references are added. On Linux **Wpf** is a stub. Evaluating its Windows condition
separately with `-p:IsWindows=true -p:EnableWindowsTargeting=true` yields 16 direct
references in both configurations. That is a project evaluation, not Windows runtime evidence.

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
