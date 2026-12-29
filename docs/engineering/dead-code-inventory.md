# Dead-Code Inventory

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-26

This inventory records conservative dead-code cleanup evidence for Meridian. It replaces the old
status snapshot route at `docs/status/dead-code-inventory.md` (historical copy retained at
[`archive/docs/status/dead-code-inventory.md`](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/status/dead-code-inventory.md)), and it is intentionally scoped to cleanup triage
rather than public API redesign.

## Scan Scope

The 2026-06-20 pass checked tracked source code for explicit removal markers and common dead-code
signals without editing `src/**`.

```powershell
rg -n "\[Obsolete" src -g '!**/bin/**' -g '!**/obj/**'
rg -n "#if\s+(false|LEGACY|DEPRECATED)|TODO\s*:?\s*remove|FIXME\s*:?\s*remove|HACK\s*:?\s*remove|throw new NotImplementedException|NotImplementedException\(" src -g '!**/bin/**' -g '!**/obj/**'
rg -n "^\s*//\s*(public|private|protected|internal|var |if \(|foreach \(|for \(|while \(|return |await |using |[A-Za-z0-9_]+\()" src -g '*.cs' -g '!**/bin/**' -g '!**/obj/**'
```

## Current Findings

| Area | Finding | Cleanup decision |
| --- | --- | --- |
| `src/Meridian.Application/Services/AutoConfigurationService.cs` | `UseCase.Research` was an obsolete alias for `Strategy`. | Removed 2026-11-25. See the migration note in `docs/reference/contract-compatibility-matrix.md`. |
| `src/Meridian.Ui.Services/Services/WorkspaceModels.cs` | `WorkspaceCategory.Research`, `WorkspaceCategory.DataOperations`, and `WorkspaceCategory.Governance` were obsolete aliases. | Removed 2026-11-25. Numeric values of the canonical members are unchanged. |
| `src/Meridian.Infrastructure/Adapters/Templates/TemplateBrokerageGateway.cs` | `TemplateBrokerageGateway` is obsolete. | Retain. It is a deterministic provider scaffold and copy target with test coverage. |
| `src/Meridian.Contracts/Workstation/WorkstationWorkspaceCatalog.cs`, `src/Meridian.Execution/Services/PaperSessionPersistenceService.cs`, `src/Meridian.ProviderSdk/ITradingCalendarProvider.cs` | Seven `*BrowserStatus` constants, `GetLivePortfolio`, and the legacy `GetSessionsAsync` / `TradingCalendarRequest` / `TradingSession` calendar members were obsolete with zero references in `src`, `tests`, and docs. | Removed. Replacements (`*BrowserMaturity`, `GetActivePortfolio`, `GetTradingCalendarAsync`) already exist. |
| `src/Meridian.Ui.Shared/Evidence/*`, `src/Meridian.Contracts/Workstation/StatementConnectorDtos.cs`, `src/Meridian.Contracts/SecurityMaster/Compatibility/*`, reporting services | The remaining `[Obsolete]` compatibility seams: pre-rename statement-to-report routes and contracts, Application-namespace Security Master aliases, the UI Shared reporting schedule store alias, and fail-closed unscoped stubs. | Removed 2026-11-25 as a deliberate breaking change. See the migration note in `docs/reference/contract-compatibility-matrix.md`. |
| `src/Meridian.Backtesting/MeridianNativeBacktestStudioEngine.cs` | `resultTask.Result` is present after `IsCompletedSuccessfully`. | No cleanup in this pass. The value read is guarded and needs behavioral review before changing async flow. |
| `src/Meridian.Infrastructure/Adapters/Robinhood/RobinhoodBrokerageGateway.cs` | Audit-style `.Result` search also matches response `.Results` properties. | No cleanup. These are collection properties, not sync-over-async calls. |
| Comment-like code scan | Matches are explanatory comments in `WorkstationEndpoints.cs`, `SchemaServiceBase.cs`, and `ParquetStorageSink.cs`. | No cleanup. They are not commented-out code tombstones. |

### 2026-12-06 pass: build tooling, scripts and one package

Each removal had zero references by file name, stem, and declared symbol across the repository
(retained evidence under `docs/testing/evidence/` excluded), and no use on any open pull request
branch. See the [2026-12-06 review](repository-quality-review-2026-12-06.md).

| Area | Finding | Cleanup decision |
| --- | --- | --- |
| `build/python/adapters/`, `build/python/analytics/`, `build/python/knowledge/`, `build/python/core/events.py`, `build/python/diagnostics/{env_diff,error_matcher,validate_data}.py` | Modules nothing imported. `buildctl.py` implements `env-diff`, `validate-data`, `metrics` and `history` itself. | Removed. |
| `build/scripts/run/{start,stop}-collector.{sh,ps1}` | Referenced nowhere, and resolved `src/Meridian` relative to their own directory, so they could not start the host. | Removed. Use `dotnet run --project src/Meridian/Meridian.csproj`. |
| `build/scripts/hooks/commit-msg`, `build/scripts/docs/test-scripts.py`, `scripts/ai/common.sh` | Never installed (`core.hooksPath` is `.githooks`), never run, never sourced. | Removed. |
| `Websocket.Client` | No type from the package is used; streaming adapters use `System.Net.WebSockets`. | Package reference and central version removed. |
| `src/Meridian.Ui.Services/Services/ErrorMessages.cs`, unused WPF workstation base view models, controls and converters | No references found, but they are public symbols or need a Windows build to prove. | Retain until a Windows-validated change removes them. |
| `Microsoft.Extensions.ObjectPool` in `Meridian.Infrastructure` | No use in code; its central version is asserted by `tests/scripts/test_central_package_versions.py`. | Retain until the pin's intent is confirmed. |

### 2026-12-07 pass: candidates only, nothing removed

Found by reference search across `src`, `tests`, docs, XAML and configuration. Nothing was built
without them. See the [2026-12-07 review](repository-quality-review-2026-12-07.md).

| Area | Finding | Cleanup decision |
| --- | --- | --- |
| `Polly.Extensions`, `prometheus-net.AspNetCore`, `OpenTelemetry.Exporter.Prometheus.AspNetCore`, `Serilog.Settings.Configuration` | No type or extension method from any of them is used. | Candidate. Remove references and central versions together, then build every project. |
| `Microsoft.Extensions.ObjectPool` in `Meridian.Infrastructure` | No use in code. `prometheus-net` depends on the package, and the central version pins that transitive copy. | Remove the project reference; keep the central version. |
| `StartupRequest`, `WizardSummary`, `StatusSnapshot`, `FSharpInteropJsonContext`, `ScoreExplanationProjection`, `PositionExtensions`, `CompositeMarketDataStore`, `ContractVerificationExtensions` | Zero references outside the declaring file; no attribute-based discovery. | Candidate. All but one are public, so the coverage report counts change. |
| `ServiceRegistry`, `ISymbolStateStore<T>` and its implementations | Zero references, but both carry `[ImplementsAdr("ADR-001", ...)]`. | Retain until ADR-001's implementation list is checked. |
| `CashSyncOrchestrationService` | Registered in `WorkstationServiceCollectionExtensions`, never resolved; used by one test file. | Candidate, with its test and registration line. |
| `CashOperationsOrchestratorService` and `Contracts/Workstation/CashOperationsDtos.cs` | Used only by one test file. Eight of its DTO names collide with records in the service above. | Retain until reviewed: removal deletes 16 public `Meridian.Contracts` types. |
| `LeanApiModels.cs`, `AccountManagementOptions`, `IProviderModuleSettingsSchema`, `FinnhubConstants` | No consumer found. Public wire, options or provider contracts; `LayerBoundaryTests` asserts `FinnhubConstants` exists. | Retain. |
| `config/score-reason-registry.json`, `build/scripts/duplication-audit.ps1`, the `Sharpino` package | Referenced by one document each, or by nothing; `Sharpino` is described as staged for migration work. | Owner decision. |

### 2026-12-08 pass: removals

Each type below had zero references outside its declaring file (C#, F#, XAML, configuration and
docs searched), no attribute-based discovery, and no DI resolution. The solution was built without
them.

| Removed | Evidence | Notes |
| --- | --- | --- |
| `StartupRequest`, `WizardSummary`, `StatusSnapshot`, `FSharpInteropJsonContext`, `ScoreExplanationProjection` (with `ScoreReasonProjection`), `PositionExtensions`, `CompositeMarketDataStore` | 2026-12-07 candidates, re-verified. | Behavior unchanged: nothing constructed or called them. |
| `ContractVerificationExtensions`, `ContractVerificationHostedService`, `ContractVerificationService` | `AddContractVerification` and `VerifyContracts` were never called by any host, so the service never ran. | `docs/reference/data-uniformity.md` claimed it validated providers; corrected. |
| `CashSyncOrchestrationService`, `ICashSyncOrchestrationService` and its 14 records, plus `CashSyncOrchestrationServiceTests` | Registered in `WorkstationServiceCollectionExtensions` and never resolved; no endpoint or view used it. | The registration line was removed with it. The tests covered only this service. |
| `DirectLendingWorkflowSupport` (internal) | None of its five static methods was called. | Mention removed from `.github/prompts/explain-architecture.prompt.yml`. |
| WPF `Workstation/Primitives`, `Workstation/Layout` and `Workstation/Diagnostics` control files | No XAML maps those namespaces; each class is an empty subclass. The live controls of the same names are in `Workstation/Controls`. | 22 empty or slot-only control classes. |
| WPF `AuditTimelineViewModel`, `RoutingMatrixViewModel`, `InspectorViewModel`, `LoadingStateViewModel`, `ValidationStateViewModel`, `DataQualityViewModelBase`, `DiagnosticsViewModel`, `ErrorStateViewModel`, `DetailWorkspaceViewModelBase`, `AsyncCommandViewModel`, `ConsoleEntryKindToBrushConverter` | Zero references, XAML included. | `WorkspaceViewModelBase`, `TableViewModel`, `FilterableTableViewModel`, `BatchedObservableCollection` and `CommandViewModel` are used and stay. |

Checked and kept in this pass: `CashForecastSelection` (an extension class whose method is called in
the same file), `CompositeProviderOptions` and `CollateralCall` (public options and contract records;
see the rules below), `TemplateBrokerageGateway` (a copy-target scaffold with tests), and the
`[Obsolete]` members of `IAggregatePortfolioService` (deprecated 2026-12-04 with a two-minor-release
window recorded in `docs/reference/contract-compatibility-matrix.md`).

### 2026-12-08 pass: dependencies and UI contract interfaces

Complements the removals above (which landed in #4074). Each item was re-checked against `src`,
`tests`, XAML, configuration and docs, and `tests/Meridian.Tests` builds without it.

| Area | Finding | Cleanup decision |
| --- | --- | --- |
| `Polly.Extensions`, `prometheus-net.AspNetCore`, `OpenTelemetry.Exporter.Prometheus.AspNetCore`, `Serilog.Settings.Configuration` | No type or extension method used; no `ReadFrom.Configuration`, `MapMetrics`, `UseHttpMetrics` or `AddPrometheusExporter` call. The `Serilog` appsettings section is bound by `LoggingOptions`, not by the settings package. | Removed: project references and central versions. `prometheus-net` itself stays (used in five projects). |
| `Microsoft.Extensions.ObjectPool` in `Meridian.Infrastructure` | No use in code. | Project reference removed. Central version kept: `prometheus-net` 8.2.1 depends on the package and `test_central_package_versions.py` asserts the pin. |
| Central versions with no `PackageReference` | Transitive pinning is on, so each was checked against the `libraries` section of every `project.assets.json` after `dotnet restore Meridian.sln --force` with full WPF, `EnableLeanIntegration` and `EnableIbApiSmoke` on, portable and with `-r win-x64` / `-r win-arm64`. `Newtonsoft.Json` resolves in 18 projects, `MaterialDesignColors` in the two WPF projects and `xunit.v3` in `Meridian.FSharp.Tests`, so those pins are live. `System.Threading.Channels`, `System.IO.Compression` 4.3.0, `System.Net.WebSockets.Client` 4.3.2 and `System.Net.Http.Json` resolve in no graph; their APIs come from the shared framework. `System.Text.Json` also resolves nowhere. | The four inert versions removed. `Newtonsoft.Json`, `MaterialDesignColors` and `xunit.v3` stay as transitive pins. `System.Text.Json` stays: `test_central_package_versions.py` asserts it alongside the `System.IO.Pipelines` pin, so retiring it is an owner decision. |
| Six interfaces in `Meridian.Ui.Services/Contracts/` (`IThemeService`, `IMessagingService`, `IArchiveHealthService`, `IBackgroundTaskSchedulerService`, `IOfflineTrackingPersistenceService`, `IPendingOperationsQueueService`) | No implementation or consumer; left over from the shared-interface promotion step in `docs/development/refactor-map.md`. | Removed. `AppTheme` (seven consumers) moved to `Contracts/AppTheme.cs`. |

Candidates found in the same pass, not acted on:

| Area | Finding | Cleanup decision |
| --- | --- | --- |
| `ConnectivityProbeService` | Never registered, but `IConnectivityProbeService` is resolved optionally by backfill registration, `BackfillWorkerService` and `DiagnosticsPageViewModel`, so those lookups always get `null`. | Retired 2026-12-14 (owner chose retirement); see the third pass below. |
| WPF `ContextMenuService`, `FloatingPageService` + `FloatingPageWindow`, `StringToBoolConverter` | No code, XAML or DI reference found. | Removed 2026-12-14 (fourth pass). |
| `ProviderOperationsResults.cs` (8 of 12 result classes), `BrokerAdapterTemplate.cs`, unused DTOs in `Contracts/Domain/MarketDataModels.cs`, unused nested constant classes in the Finnhub, Polygon, Alpaca and IB adapters | Declaration-only. Public contracts, scaffolds or provider reference constants. | Retain until each owner reviews; not removed as cleanup. |
| `BrokerStatementNormalizer` and the unwired DataIntegration monitors | Unreferenced. | Retain: held for the data-quality activation lane (#3918), per the 2026-12-03 opportunity review. |

### 2026-12-13 pass: removals, false positives and tracked items

Baseline `492b68a9`. Every 2026-12-07 and 2026-12-08 candidate above was re-checked; all listed
removals are still absent. New candidates came from a declared-type scan across `src`, `tests`,
`benchmarks` and `tools` (C#, F#, XAML, JSON), then a member-level search of every constant,
record and method name, with no extension filter.

| Area | Finding | Cleanup decision |
| --- | --- | --- |
| `src/Meridian.Application/DirectLending/DirectLendingWorkflowTopics.cs` | Internal topic constants and three internal message records for a direct-lending workflow bus that was never wired. No name or topic string appears anywhere else. | Removed. |
| Five `*ProjectionSchema` records in `src/Meridian.Platform/FundOperationsPersistence/CanonicalProjectionSchemas.cs` | No constructor, writer, serializer or test uses them. `IShadowProjectionWriter.WriteAsync` takes an `object` payload and no caller constructs these records. | Removed. The used `NoOpDomainProjectionReconciliationJob` from the same file now lives in `NoOpDomainProjectionReconciliationJob.cs`. |
| `NullSecurityValidationSnapshotStore` | Never registered or constructed. It returned an empty snapshot id and hash, so wiring it would have dropped retained validation evidence. | Removed. `FileSecurityValidationSnapshotStore` remains the only implementation. |
| `AlpacaOptionsHttpClientConfiguration`, `PolygonOptionsHttpClientConfiguration` | The type names have no other reference, but their extension methods are called by `HttpClientConfiguration` and carry the redirect and header-logging hardening for credentialed option clients. | **False positive. Retain.** Type-name scans must exclude extension classes by shape, not only by `*Extensions` suffix. |
| `DomainReadSwitch` | No caller. | Retain as the documented persisted-projection cutover seam; the Platform README now says it has no reader yet. |
| `StatementReconciliationAggregate`, `ReconciliationCaseEvent` (`Meridian.Domain`) | Unreferenced public domain types beside used reconciliation records. | Retain until the reconciliation owner confirms the statement-case model is not planned. |
| `IQualityAnalyzerRegistry`, `IQualityAnalysisEngine`; `ITradeSource`, `IQuoteSource`, `IDepthSource`, `IDailyBarSource`, `IIntradayBarSource` | Interfaces with no implementation. | Retain: data-quality activation lane (#3918) and public `ProviderSdk` surface. |
| Five `[Fact(Skip = "Quarantined ... (a3a01eff)")]` tests in `tests/Meridian.Tests/Ui/AccountingSystemIntegrationServiceTests.cs` | The skip reasons were stale: the test bodies had been rewritten for the certification-artifact contract, and `HasLedgerBookScopedTenantAdministrationEvidence` is no longer a no-op. All five pass un-skipped. | Re-enabled; the five `build/config/testing/test-skip-register.json` entries were removed and a status note added to AR8-39 in `docs/product/plans/adversarial-review-2026-08-remediation-plan.md`. |
| Unreferenced scripts (`scripts/dev/prepare-next-work-acceptance.ps1`, `scripts/wpf_finance_ux_checks.py`, `build/scripts/ci/check-endpoint-cancellation.py`, `build/scripts/publish/measure-size.ps1`, `tools/codex/desktop-workspace-generator.ps1`, and others cited only by their own docs or tests) | Not run by any workflow, make target or hook. | Owner decision. Several are cited as evidence producers in dated testing records. |

Documentation stubs removed in the same pass: `docs/operations/service-level-objectives.md` (its
only links were the operations README and the operator migration table, which keeps the old path
as a routing row) and `docs/product/reviews/adversarial-program-review-2026-08-25.md` (no inbound
links; `docs/product/review-history.md` keeps the archived permalink).

### 2026-12-14 pass: unreferenced private, internal and helper types

Baseline `5ea4b348`. A declared-type scan (15,544 names in `src/**/*.cs`) counted whole-word
occurrences across `src`, `tests`, `benchmarks`, `tools`, `docs`, `build`, `config`, `scripts`,
`deploy` and `.github`, then checked static classes by member name so extension classes are judged
by their methods. Each removal below had no reference outside its own declaration, no test, no DI
registration, no reflection or XAML use, and no use on an open pull request branch.

| Area | Finding | Cleanup decision |
| --- | --- | --- |
| `PolygonTickerResponse`, `PolygonTickerData` (private, `TradingParametersBackfillService`) | The service parses Polygon ticker details with `JsonDocument`; these records were never deserialized. | Removed. |
| `ExportPreviewRequest` (private, `ExportEndpoints`) | No route binds it. | Removed. |
| `DocumentListCandidate` (private, `FileEvidenceArtifactStore`) | Never constructed; `VerifiedDocumentCandidate` is the record in use. | Removed. |
| `AccountingProductionReadinessEvidenceScope` (internal, `Meridian.Contracts`) | No caller. `AccountingReportPackageService` carries its own private scope matcher, which is the one that runs. | Removed. |
| `ConfigStoreExtensions.UseWebDefaultPath` (`Meridian.Ui.Shared`) | Not an extension method and never called; the web `ConfigStore` constructor already supplies the web default path. | Removed. |
| `ProviderAvailabilityExtensions.GetAvailabilitySummaryAsync`, `ProviderAvailabilitySummary` | Never called; the record was only its return type. | Removed. |
| `ValidationExtensions.Combine` (`Meridian.Ui.Services`) | Not an extension method and never called. | Removed. |
| `ThreadLocalSequenceGenerator` (`Meridian.Core`) | No reference in `src`, `tests` or `benchmarks`. | Removed. |
| `NullSecurityMasterAccountingEventSourceAdapter` | Never registered or constructed; the consumer takes a nullable adapter and the host registers the real one. | Removed. |
| `StrategyRunStoreOptions` | No configuration binding or constructor use. | Removed. |
| `AccountOversightJsonContext`, `BondPerformanceJsonContext` | No `.Default` or resolver use. | Retain under the serialization-context rule; owner decision. |
| Unreferenced public `Meridian.Contracts` DTOs (options, provider-routing, quality, export, reconciliation rollout, direct-lending replay, report-pack request and OAuth start/callback records, about 45 types) | No C#, F#, XAML or TypeScript consumer; listed only in the generated contract manifest. | Candidates only. Public contracts need a separate reviewed change and a manifest regeneration. |
| Types referenced only by their own test file (`CredentialValidator`, `PositionLotSelector`, `MiddleOfficeOperationsService`, `ReconciliationCaseService`, `PreferredReturnCalculator`, `CarriedInterestClawbackCalculator`, `BrokerCustodianMatchingPipeline`, `OperationalScheduler`, `DurableAutomatedJournalPoster`, and several `Meridian.Ui.Services` services) | Tested but not wired into any host. Several are documented as planned seams or calculation engines. | Owner decision: wire or retire. Not cleanup. |
| WPF types with no code or XAML reference (`WorkspaceCompositionDefinition`, `WorkspaceCompositionSlot`, `WorkstationFilterModel`, `DataQualitySummaryModel`, `SearchFilterBarControl`, `KeyboardShortcut`, `TickerUpdateMessage`) | Candidates. | Removed 2026-12-14 (fourth pass). |
| `FileShadowProjectionWriter`, `IShadowProjectionWriter`; `IReconciliationFeedAdapter`, `IBrokerCustodianReconciliationFeedAdapter`; `DocumentedContractAttribute`; unused enums `BrokerType`, `HistoricalBarSessionDisposition`, `ConflictStrategy` | Unregistered seam, interfaces with no implementation, an attribute never applied, and enums no member is typed as. | Candidates. Confirm no persisted data or planned lane depends on them before removal. The two reconciliation feed interfaces and the `BrokerType` and `HistoricalBarSessionDisposition` enums were confirmed and removed in the dead-event pass below. |

Direct package references removed in the same pass. In each project no type or extension method of
the package is used, the package still reaches the project transitively where another project owns
it, and the full solution builds without the reference.

| Project | Package reference removed | Evidence |
| --- | --- | --- |
| `Meridian.Application` | `Microsoft.Extensions.Http.Polly`, `Serilog.Sinks.Console`, `Serilog.Sinks.File` | No `AddPolicyHandler` or `HttpPolicyExtensions` use (only `Meridian.Infrastructure` has it); the only `WriteTo.` call is in `Meridian.Core`, which references both sinks. |
| `Meridian.Infrastructure` | `FluentValidation` | No validator or `using FluentValidation`; `Meridian.Core` and `Meridian.Application` own the validators. |
| `Meridian.Ui.Services` | `Microsoft.Extensions.Http.Polly` | No Polly HTTP policy use. |
| `Meridian.Ui.Shared` | `Serilog` | No Serilog use in the project. |
| `Meridian.Risk`, `Meridian.Strategies` | `Microsoft.Extensions.DependencyInjection.Abstractions` | No DI namespace or type use. |

Checked and kept, or left for an owner decision:

| Area | Finding | Decision |
| --- | --- | --- |
| `System.Security.Cryptography.ProtectedData` in `Meridian.Application` | Not used in the project, but `Meridian.Wpf` uses `ProtectedData` without its own reference and receives it through this one. | Retain until `Meridian.Wpf` references the package itself. |
| `Swashbuckle.AspNetCore` in `Meridian.Ui.Shared` | No Swashbuckle type is used; Swagger is wired in the `Meridian` host, which has its own reference. | Candidate. Not removed in this pass. |
| Package references in `Meridian.Wpf` (`Microsoft.Extensions.Http.Polly`, `Microsoft.Extensions.Logging.Debug`, `ZstdSharp.Port`) and in test projects (`Microsoft.AspNetCore.Mvc.Testing`, `System.Reactive`, `Npgsql`, `Microsoft.Extensions.TimeProvider.Testing`) | No use found by namespace search. | Test-project references removed 2026-12-14 (third pass). The WPF ones stay candidates; see the fourth pass. |
| Project references `Meridian.Documents` → `Meridian.Contracts`, `Meridian.Execution.Tests` → `Meridian.Domain` / `Meridian.Identity` / `Meridian.Reporting`, `Meridian.Storage.Tests` → `Meridian.Infrastructure` | No namespace use in the evaluated sources. | Candidates. Removing them changes the generated dependency graph and the project-reference architecture tests' inputs. |

### 2026-12-14 pass: never-raised events and confirmed candidates

Baseline `47605037`. The marker audit found no live `TODO`, `FIXME` or `HACK` comments in `src` or
`tests` (the 118 `TODO` hits are generated README checklists, sentinel lists and fixtures; all 49
`NotImplementedException` hits are in test doubles). The real cleanup signal was seven
`#pragma warning disable CS0067` blocks: each hid a public event that nothing raised and nothing
subscribed to. Each removal below had no reference outside its declaration across `src` (WPF
included), `tests`, `benchmarks`, `tools`, XAML, JSON and docs, and no use in any open pull request
diff. The solution builds without them.

| Removed | Evidence | Notes |
| --- | --- | --- |
| `CredentialTestingService.OnTokenRefreshed` | Its pragma said it would be raised "when OAuth refresh is implemented". Refresh is implemented in `OAuthTokenRefreshService`, whose own `OnTokenRefreshed` is raised and subscribed to by three test classes. | Superseded marker. The service itself was removed on 2026-12-23. |
| `BackfillScheduleManager.ScheduleDue` | Its pragma said "when schedule timer is implemented". Scheduling polls instead: `ScheduledBackfillService` calls `GetDueSchedules()`. | Superseded marker. |
| `BackfillRequestQueue.OnRequestReady` | "Reserved for future extensibility" on a sealed class; no subscriber. | Removed. `StateChanged` and the completion events stay. |
| `EventReplayService.EventReplayed` and `.ProgressChanged`, with `ReplayEventArgs` and `ReplayProgressEventArgs` | Never raised, no subscriber. The three tests that only checked the args classes' property defaults went with them. | `StateChanged` and `ReplayStateChangedEventArgs` (raised and tested) stay. |
| `TimeSeriesAlignmentService.ProgressChanged`, `AlignmentProgressEventArgs`, `AlignmentResponse`, `AlignmentPreviewResponse` | Never raised; the two response classes were never deserialized or constructed. | — |
| `LeanIntegrationService.BacktestStatusChanged`, `BacktestStatusChangedEventArgs` | Never raised, no subscriber. | `BacktestState` stays (used by other Lean DTOs). |
| `IReconciliationFeedAdapter` + `CanonicalReconciliationFeedRecord`; `IBrokerCustodianReconciliationFeedAdapter` + `BrokerCustodianFeedBatch` | Two competing, never-implemented feed-reader seams; each record was used only by its interface. No reconciliation pull request (#4234, #4235, #4258) implements either. | `ReconciliationMatchTier`, `BrokerCustodianFeedDescriptor` and `CanonicalReconciliationRecord` are used and stay. A future feed reader should start from `BrokerCustodianMatchingPipeline`'s inputs. |
| `BrokerType`, `HistoricalBarSessionDisposition` | No member, column or serializer is typed as either enum, so nothing persisted depends on them. `HistoricalBarIncrementalImport` reports identical and revised session counts directly. | — |
| `LedgerDefinition` (`AccountingClose`) | No constructor or consumer. | — |
| `CorporateActionInboxApplyRequest` | The inbox-apply route it served returns 410 Gone with no body binding. | The 410 route tombstone stays. |
| `StrategyActionResult` (`StrategyLifecycleEndpoints`) | No endpoint returns it; no TypeScript consumer. | — |

Changed without removal: `TemplateBrokerageGateway`'s summary and `[Obsolete]` message told users to
"fill in the TODOs", but the scaffold has no TODO markers; they now say to replace the scaffold
methods. Retained evidence logs under `docs/testing/evidence/` keep the old message text.

Checked and kept:

| Area | Finding | Decision |
| --- | --- | --- |
| `IBBrokerageGateway`, `EnhancedIBConnectionManager` CS0067 blocks | Events required by the `IIBBrokerageClient` contract in non-IBAPI builds. | Retain; already justified inline. |
| `DirectLendingDatabaseFactAttribute` skip-register entry with reason `"reason"` | Looks like a placeholder, but `check-test-skip-register.py` keys non-literal skips on the expression text (`Skip = reason;`). | Retain. Not stale. |
| `ConflictStrategy` | Unused enum, but `docs/architecture/storage-design.md` shows it in a design snippet. | Candidate with that doc edit. |
| `ReportingApprovalDecision`, `ReportingApprovalAction` | Unused, but the dated reporting operating-model review named them as the approval model. Approvals actually run on `GovernedReportingState` and the governance coordinator. | Removed 2026-12-23: they described a second approval model that nothing enforced. The review now names the live types. |
| `LedgerReportSchedule`, `LedgerReportSchedulePlanner.Project`, `LedgerScheduledReportExportPackageBuilder`, `LedgerClientReportExportService.BuildClientDeliverables` | Only tests build a schedule. The hosted scheduler shares the planner's period boundaries, `docs/architecture/ledger-architecture.md` documents the contract, and accepted roadmap item `W9-REPORT-005` cites the builder as evidence. | Retain (decided 2026-12-23). It is a library contract, not a second scheduler. |
| `CreateManualOverrideCommandRequest`, `ClearManualOverrideCommandRequest` | Unused public aliases documented as "preserved for older callers". | Retain under the route-alias rule. |
| `IConfigurationProvider.cs` (`Meridian.Core.Config`) and `ServiceRegistryExtensions` | No implementation or caller, but carry `[ImplementsAdr("ADR-001", ...)]`. | Decide together with `ServiceRegistry`. |
| WPF `ContextMenuService`, `FloatingPageService` + `FloatingPageWindow`, `StringToBoolConverter`; `Meridian.Ui.Services` `ErrorMessages` | Still unreferenced. | The WPF types were removed in the fourth pass below. `ErrorMessages` stays a candidate. |
| `ReportPackDeliveryService.DeliverLatestForTemplate` | No caller or test. It chose the newest published pack for a template across every tenant, so wiring it up could have delivered another tenant's report. | Removed 2026-12-23. Scheduled delivery uses the release handoffs in `ReportingScheduleService`. |

### 2026-12-14 second pass: duplicate implementations and forwarding wrappers

Baseline `9e6cb407`. A search for compatibility wrappers, forwarding classes and duplicated type
bodies across `src` and `tests`, with each consumer traced through `using` resolution, DI
registration and open pull request diffs.

| Area | Finding | Cleanup decision |
| --- | --- | --- |
| `src/Meridian.Ledger/CurrencyCodeCatalog.cs` | Static wrapper; all six members forwarded to `Meridian.Core.ReferenceData.CurrencyCodeCatalog`. Ten files resolved it through `using Meridian.Ledger;` while eleven others used Core directly. | Removed. The ten consumers now use the Core catalog. Behavior unchanged. |
| `Meridian.Ui.Shared.Services.OmsIntegrationService` + `InMemoryOmsIntegrationApiHandler`, and `Meridian.Ui.Services.Services.Integrations.OmsIntegrationApiHandler` + `AddOmsIntegrationApiHandlers` | The internal Ui.Shared handler and the Ui.Services handler had identical bodies. `AddWorkstationSharedServices` registered the first and `UiServer` immediately replaced it with the second. | Consolidated into `src/Meridian.Ui.Shared/Services/OmsIntegrationApiHandler.cs`, registered once by `AddWorkstationSharedServices`. The type name keeps no `InMemory` prefix, so production composition is unchanged; AR8-27 still tracks durable storage. |
| `Iso4217Currencies` (Contracts) vs `CurrencyCodeCatalog` (Core) | Two hand-maintained ISO lists had drifted: Security Master accepted the withdrawn `ANG` and `BGN` and missed `XAD`. | Retained both: they differ on purpose in case rules, historical codes and `GBX`. The Security Master list was corrected and `CurrencyCodeCatalogAgreementTests` now fails when they drift. |
| `StrategyRunContinuityDetail` / `StrategyRunContinuityDto`, `OperatorInboxDto.WorkItems`, `LedgerAccountSummary.Debits` / `Credits`, `SequenceErrorStatistics.Retained*` | Documented compatibility aliases on public records. | Retain: serialized or public contracts, so not cleanup. |
| `Meridian.Ui.Shared.Services.ConfigStore` wrapper | Thin wrapper around the Application `ConfigStore` that supplies the web default path. | Retain: it carries the web default; #4248 removed its unused extension. |

### 2026-12-14 third pass: last transitional docs lane and unused package references

Baseline `c5dfe771`. Each consumer below was traced through C#, TypeScript, Python tooling, skills
(all three host copies), docs and open pull request diffs.

| Area | Finding | Cleanup decision |
| --- | --- | --- |
| `docs/operations/` (transitional lane) | Four files remained: a README, two redirect stubs and one live guide. `validate-docs-structure.py` warned on the folder in every run. | Retired. The live guide moved to `docs/development/cleanup-and-maintenance.md`. The README and the `operator-runbook.md` and `live-execution-controls.md` stubs were removed. The `docs/operators/README.md` legacy-path table still maps every old path. The validator now treats a recreated `docs/operations/` as an unexpected folder. |
| `SetupAssistantPlanner.LiveExecutionDocumentation` | Operators enabling live execution were sent to the `live-execution-controls.md` redirect stub. | Now names `docs/engineering/live-trading-engine.md`, which documents `Execution:Brokerage:LiveExecutionEnabled`. `SetupAssistantDocumentationLinkTests` fails when any Setup Assistant `*Documentation` path is missing, under `docs/operations/` or a redirect stub. |
| `docs/security/security-remediation-backlog.md` weekly cadence | Cited a "Security remediation cadence" section of `docs/operations/operator-runbook.md`. That section exists in neither runbook, including the pinned archive copy. | Dangling citation replaced with a note. The weekly review rule is unchanged. |
| Codex `doc_route.py` `operations` route | Recommended creating docs in `docs/operations/`, with a special `prefer-docs-operators-for-new-doc` branch. | The `operations` kind now aliases `docs/operators/`, and the special branch and its flag are removed. |
| `Swashbuckle.AspNetCore` in `Meridian.Ui.Shared` (2026-12-14 candidate) | No Swashbuckle type, `AddSwaggerGen` or `UseSwagger` call in the project; Swagger is wired in the `Meridian` host. | Project reference removed; the host keeps its reference and the central version. |
| Test project package references (2026-12-14 candidates) | No use: `Microsoft.AspNetCore.Mvc.Testing` in `Meridian.Execution.Tests` (no `WebApplicationFactory` or `TestServer`); `System.Reactive` in `Meridian.Tests` (only the BCL `IObservable<T>`); `Npgsql` in `Meridian.Demo.Tests` and `Meridian.Rehearsal.Tests`; `Microsoft.Extensions.TimeProvider.Testing` in `Meridian.Connectivity.Fix.Tests`. | Removed. `Meridian.Tests` keeps `Mvc.Testing` (it uses `TestServer`), and `Meridian.Rehearsal.Tests` keeps `TimeProvider.Testing` (`FakeTimeProvider`). Central versions stay because other projects still reference each package. |
| `ConnectivityProbeService`, `IConnectivityProbeService` and the `OfflineFirstMode` switch (2026-12-08 candidate) | No host registered the probe, so every optional lookup got `null`. `OfflineFirstMode` therefore never paused backfill, and the WPF Diagnostics "Connectivity" row always read "Unknown" beside a red dot. The owner chose retirement over registering a 60-second probe of `connectivitycheck.gstatic.com`. | Removed: the probe and its interface, the offline branches, the subscription and requeue in `BackfillWorkerService`, the `CreateServices` probe parameter and its registration lookup, and the WPF Diagnostics connectivity row, view-model state and its subscription-cleanup test. `OfflineFirstMode` stays on `AppConfig` and in the schema so existing files load; `ConfigurationPipeline` warns when it is true (`ConfigurationUnificationTests.ConfigurationPipeline_RetiredOfflineFirstMode_LoadsWithWarning`). The ADR-010 evidence link now points to `AlpacaCorporateActionProvider`. No runtime behavior changes, because none of the removed code ever ran. |
| `BackfillRequestQueue.RequeueInFlightAttemptAsync` | Its only production caller was the offline requeue branch removed above. A lifecycle test still uses it to build the stale-attempt-token scenario. | Retain. It is an internal queue primitive whose stale-token test still guards `CompleteRequestAsync` and `CancelInFlightRequestAsync`. Remove it together with that test only if the token scenario gets another construction. |
| Direct project references found transitive-only on 2026-12-14 (`Meridian.Documents` → `Meridian.Contracts`, `Meridian.Execution.Tests` → `Domain` / `Identity` / `Reporting`, `Meridian.Storage.Tests` → `Infrastructure`) | Removing a reference that also arrives transitively changes no compiled code, so a successful build proves nothing. | Retain. The reference is declaration-only, and removal changes architecture-test inputs for no behavior gain. |

### 2026-12-14 fourth pass: unreferenced WPF types

Each type below was traced through C#, XAML (`x:Type`, `x:Static`, resource keys and `clr-namespace`
imports), DI registration, `nameof`, string literals, the `Meridian.Wpf.csproj` compile items,
`tests/Meridian.Wpf.Tests` and open pull request diffs. Linux builds `Meridian.Wpf` only as a stub, so the
Windows `verify-desktop` job is the compile proof.

| Area | Finding | Cleanup decision |
| --- | --- | --- |
| `ContextMenuService` | Lazy singleton with no caller; views build context menus in XAML. | Removed. |
| `FloatingPageService` and `FloatingPageWindow` (`.xaml` and `.xaml.cs`) | No caller. The split-pane `PaneDropAction.FloatWindow` goes through `WorkspaceLayoutManager` and the AvalonDock host, not this service. | Removed. A `floating-page-positions.json` written under local app data by an older build is left in place and is no longer read. |
| `StringToBoolConverter` | Not keyed in any resource dictionary or used by any binding. | Removed. |
| `WorkspaceCompositionDefinition` and `WorkspaceCompositionSlot` | The only file in `Workstation/Composition/`; no reference. | Removed with the folder. |
| `WorkstationFilterModel`, `DataQualitySummaryModel` | No reference outside `WorkstationPresentationModels.cs`. The sibling inspector, diagnostics, audit and routing models are used. | Removed. |
| `SearchFilterBarControl` | Empty `ContentControl` subclass with no XAML or code use. | Removed; the three grid controls in the same file stay. |
| `KeyboardShortcut` (`Models/AppConfig.cs`) | No reference and no JSON context registration; it was the file's only type. | Removed with the file. |
| `TickerUpdateMessage` | No publisher or subscriber. | Removed. The `MessageTypes.TickerUpdate` name stays with the other public message-name constants. |
| Private and nested WPF helper types reported by a declared-type scan (DTOs, API-client adapters, strategy stubs) | Each is used inside its own file. | False positives; retain. |
| Package references in `Meridian.Wpf` (`Microsoft.Extensions.Http.Polly`, `Microsoft.Extensions.Logging.Debug`, `ZstdSharp.Port`) | No namespace use in `src/Meridian.Wpf`. `ZstdSharp.Port` carries a project comment and may pin a transitive version. | Candidates. Removing a package can change restore results, which only a Windows build of the real project proves. Remove them in a separate Windows-validated change. |

### 2026-12-15 pass: superseded governance-gate copies

Baseline `b0934d86`. Each gate below had one enforced implementation and one copy that nothing
called. The copies disagreed with the enforced gate, so a later caller could have picked the weaker
one. Each was traced through C#, F#, XAML, TypeScript, DI registrations, JSON contexts, docs and
open pull request diffs.

| Area | Finding | Cleanup decision |
| --- | --- | --- |
| `ExecutionEndpoints.TryRejectOrderRoutingForPhaseGate` and its private `IsLiveProductionRouting` | Private, never called. A copy of the phase checks in `BrokerageOrderPlacementGate.Evaluate`, but it decided "live" from the gateway name where the real gate uses `ExecutionMode`, and it lacked the capability and validation-artifact checks. | Removed. `BrokerageOrderPlacementGate` is the only phase gate. |
| `BacktestToLivePromoter.MeetsPromotionThresholds` / `EvaluatePromotionThresholds`, F# `PromotionInterop.EvaluateBacktestPromotion` | No production caller. They fed fixed "every other gate passes" inputs to the F# policy, so they skipped the walk-forward, trust-evidence, circuit-breaker and override rules that `PromotionService` enforces (brainstorm `DEP-3`). | Removed. `PromotionService` -> `PromotionInterop.EvaluatePromotionPolicy` is the only evaluation path. `BacktestToLivePromoter.CreatePromotionRecord` stays. The three tests now build the equivalent paper-target policy input. |
| `Meridian.Risk.Rules.DrawdownCircuitBreaker`, F# `RiskRules.drawdownCircuitBreaker`, `RiskInterop.EvaluateDrawdownCircuitBreaker`, `RiskContext.InitialCapital` / `MaxDrawdownPercent` | Never composed by a host. It reported under the same rule name as the enforced `DrawdownGuardrailRule` but measured loss since inception, not from the persisted high-water mark. | Removed with its nine unit tests. `RiskInterop.CreateContext` loses its two drawdown parameters. The HTTP rule name `DrawdownCircuitBreaker` belongs to the guardrail and is unchanged. |
| `IPositionTracker.GetPortfolioValue`, `GetCash`, `GetUnrealizedPnl`, `GetRealizedPnl` | `GetPortfolioValue` lost its only rule consumer with the breaker. | Retain. Public SDK interface with two implementations; narrow it in a separate change. |
| `docs/diagrams/uml/sequence-diagram-strategy-promotion.puml` and `sequence-diagram-paper-trading.puml` | Still draw `MeetsPromotionThresholds` and a `DrawdownCircuitBreaker.Validate()` step. The promotion diagram was already stale (it also names an `EvaluatePaperPromotion` that never existed). | Redrawn 2026-12-16 (see that pass). |

### 2026-12-16 pass: duplicate artifacts, a second maintenance lane and stale diagrams

Baseline `0c2a2b73`. Each item was traced through C#, F#, XAML, Python, shell, make, workflows,
skills (all three hosts), docs and open pull request diffs.

| Area | Finding | Cleanup decision |
| --- | --- | --- |
| 13 kebab-case PNGs in `docs/diagrams/uml/` (`use-case-diagram.png`, `sequence-diagram.png`, `state-diagram*.png`, `timing-diagram*.png` and others) | LFS copies of older renders. PlantUML names output after the `@startuml` title, so the render step writes only the titled `{png,svg}` files listed in `maintained-generation-outputs.json`; nothing regenerated or linked these. The only other mention is the dated `lfs-migration.json` evidence manifest. | Removed. The README inventory lists only the titled artifacts. The evidence manifest is unchanged: it records the files at its capture commit, and git history keeps them. |
| `sequence-diagram-strategy-promotion.puml`, `sequence-diagram-paper-trading.puml` (2026-12-15 candidate) | Drew the removed `MeetsPromotionThresholds` / `EvaluatePaperPromotion` path and the removed `DrawdownCircuitBreaker` rule. | Redrawn: promotion goes through `PromotionService.EvaluateAsync` -> `PromotionInterop.EvaluatePromotionPolicy` and `ApproveAsync` -> `BacktestToLivePromoter.CreatePromotionRecord`; the paper-trading risk step names `DrawdownGuardrailRule`. Rendered with PlantUML 1.2026.9, the version in the committed SVGs; the CI image may lay text out slightly differently. |
| `scripts/ai/maintenance.sh` and the `ai-repo-updater.py` `maintenance-light` / `maintenance-full` commands | A second implementation of the maintenance lanes. `make ai-maintenance-*` and `route-maintenance.sh` run `maintenance-light.sh` / `maintenance-full.sh`; the Python lane was reached only through `maintenance.sh`, which only `setup.sh` help text named. It had drifted (it advised installing the .NET 9 SDK and built the whole solution). | Removed, with `MaintenanceStep`, `detect_environment` and the `--status-file` / `--summary-file` flags. `setup.sh` now suggests the two shell lanes. `MaintenanceEntryPointTests` fails if setup or make suggests a missing `scripts/ai` script or the updater regains a maintenance command. |
| `SecurityMasterMapping.FromProjectionPayload`, `SecurityMasterConflictDetection.DetectForProjection`, `SecurityEconomicDefinitionAdapter.GetSubType` | `internal` helpers with no caller. Ingest conflict detection uses the batch `DetectForProjections` in both conflict services. | Removed. No behavior change. |
| `IAggregatePortfolioService.GetCrossStrategyExposure` / `GetNetPositionForSymbol` | `[Obsolete]` since 2026-12-04 with only test callers. | Retain until the two-minor-release or 60-day window in `contract-compatibility-matrix.md` ends (not before 2027-02-02). |
| Dash-named wrappers in `build/scripts/ai/` (`context-budget.py`, `promptfoo-adapter.py`, `throughput-metrics.py` and three more) | Six-line CLIs over importable underscore modules. | Retain: deliberate pattern (dash-named CLI, importable module), and the docs name the dash form. |
| Scripts cited only by docs or their own tests (`prepare-next-work-acceptance.ps1`, `wpf_finance_ux_checks.py`, `measure-size.ps1`, `duplication-audit.ps1`, `desktop-workspace-generator.ps1`, `ui-shared-inventory.py`, `validate-design-module-conformance.py`, `compare_benchmarks.py` and others) | No workflow, make target or hook runs them. Several are cited by dated evidence. | Candidates; owner decision per script. |
| Unused public members found by a declared-name scan: `StatementReconciliationRun`, `ProviderTrustSnapshot`, `DrawdownSchedule`, `UflOutboxMessage<T>`, `IDecisionKernel`, unused Contracts DTOs, `JsonElementExtensions` getters, `MarketEvent.Create*` factories, `PathValidation.IsWithinBase` | Public or SDK surface, or (for `IsWithinBase`) a security guard whose missing caller should be reviewed before removal. | Candidates. Remove public members in a separate reviewed change. |
| `docs/engineering/plans/browser-workstation-ux-program.md` and four overlapping browser UX plans | Implemented plan plus several active plans on one subject. | Candidate for a docs consolidation pass; two are cited from roadmap data and source READMEs. |

### 2026-12-19 pass: unwired execution models and a multiplier-blind valuation

Baseline `574dc36a`. An architectural-subtraction review of strategy, backtest, portfolio, order and
execution code. Each removal was traced through C#, F#, XAML, TypeScript, DI registrations, JSON
contexts, project files, docs and open pull request diffs. None had a production constructor,
registration, serializer or caller, so no booked amount, order decision or persisted value changes.

| Area | Finding | Cleanup decision |
| --- | --- | --- |
| `IPosition.NotionalValue`, `ExecutionPosition.NotionalValue`, `Meridian.Backtesting.Sdk.Position.NotionalValue` | Three copies of `Quantity * lastPrice` with no caller in `src`, `tests` or `benchmarks`. They ignored `ContractMultiplier` and percent-of-par quotation, so the first caller would have valued an option, future or bond position at the wrong scale. Every live valuation already goes through `LotQuantity.ValueAtPrice` or the portfolio's multiplier-aware market value. | Removed. `OpenLot.NotionalValue` (multiplier-aware, used by the ledger export) stays. |
| `Meridian.Execution.Derivatives` (`IDerivativePosition`, `OptionPosition`, `FuturePosition`, `DerivativeKind`) and `Meridian.Execution.Sdk.Derivatives` (`OptionDetails`, `FutureDetails`, `OptionGreeks`) | A second position model used only by `DerivativePositionTests`. Production holds options and futures as `ExecutionPosition` / `PaperPosition` with `ContractMultiplier`, and `PaperTradingPortfolio.ApplyVariationMarginSettlement` owns daily settlement. The copy was still being maintained: a 2026-11 audit fix changed `FuturePosition.UnrealizedPnl`, which nothing reads. | Removed with its 16 test cases. `PaperTradingPortfolioVariationMarginTests` and `OrderFillProcessorTests` hold the hand-calculated futures and option expectations for the path that runs. |
| `Meridian.Execution.MultiCurrency` (`IFxRateProvider`, `InMemoryFxRateProvider`, `FxRate`, `MultiCurrencyCashBalance`) | An FX rate seam with one in-memory implementation, no consumer and no registration, plus a second cash-balance model beside the portfolio's cash. The 2026-12-07 reference-rates review rejected wiring a fixing source into it. | Removed with its 25 test cases. `IReconciliationFxRateProvider` is the FX seam that has consumers and is unchanged. |
| `OrderManagementSystem.CreateDeterministicFillId` and the private `OrderFillProcessor.CreateDeterministicFillId` | Two wrappers that discarded two of their three arguments and forwarded to `PaperSessionFillRecord.ComputeCanonicalFillId`. The OMS one was called only by a test. | Removed. `OrderFillProcessor` calls the identity authority directly, and `CreateTradeExecutedEvent` loses the cumulative-quantity parameter that only fed the wrapper. A new `OrderFillProcessorTests` case asserts the published fill id is the canonical id for any account or prior filled quantity. |

Checked and kept:

| Area | Finding | Decision |
| --- | --- | --- |
| `Meridian.Execution.TaxLotAccounting` (`ITaxLotSelector`, `TaxLotSelectors`, `TaxLotAccountingMethod`) | No production caller, and a fourth FIFO/LIFO/HIFO ordering beside `OpenLotReliefService`, `SimulatedPortfolio` and `PaperPosition`. | Retain. `CanonicalLotReliefParityTests` uses it as the execution leg of the three-way relief parity check, and the 2026-12-14 open-source acquisition plan (NO03) names `TaxLotSelectors.SpecificId` as its relief entry point. |
| `Meridian.Execution.Allocation` (`IAllocationEngine`, `ProportionalAllocationEngine`, `BlockTradeAllocator`) | Tests only. `BlockTradeAllocator` posts ledger lines directly, outside the governed fill-posting path. | Owner decision. The 2026-12-11 session-fill review describes block allocation as an existing capability, so removing it is a product statement, not cleanup. If it is wired, route its postings through the fill-accounting handoff. |
| `CanonicalOpenLotAdapter`, `CanonicalTaxLotAdapter` | Called only by tests. | Retain: documented shadow-cutover guards for the canonical lot contract. |
| `ExecutionFill` and `FillType` | Reached only through `PaperSessionPersistenceService.RecordPaperFillAsync`, whose callers are tests. | Removed 2026-12-21; see the third pass of that date below. |
| `IShadowBookValuationService`, `IWalkForwardService`, `IReconciliationCaseWorkflowService` | Single-implementation interfaces with no substitute and no interface-typed consumer (the walk-forward one was registered only by the WPF feature module). | Candidates for a separate change. The WPF registration, which nothing resolved, was removed 2026-12-24. |
| `ICarryForecastOverlay` and `CarryTradeBacktestStrategy` | The interface has no implementation and the strategy is never constructed. | Candidate. Public Backtesting SDK surface. |

### 2026-12-20 pass: retired ADR-001 scaffolding and consolidated intercompany guards

Baseline `c5390856`. Each removal was traced through C#, F#, XAML, TypeScript, JSON, project files,
DI registrations, reflection attributes, docs, tooling and the diffs of all 14 open pull requests.
None had a constructor, registration, serializer or caller, so no booked amount, order decision or
persisted value changes. ADR-001 keeps more than 80 `[ImplementsAdr]` implementers, so dropping
these three carriers does not leave the decision without evidence.

| Area | Finding | Cleanup decision |
| --- | --- | --- |
| `src/Meridian.Core/Config/IConfigurationProvider.cs` (`IConfigurationProvider`, `ConfigurationProviderExtensions`, `ConfigurationSection`, `ProviderOptionsBase`, `ConfigurationChangedEventArgs`, `ConfigurationSource`, `ConfigurationMetadata`, `ConfigurationValidation*`) | A second, never-implemented configuration abstraction beside the one hosts use (`ConfigStore`, `AppConfig`, `ConfigurationPipeline`). No implementation, caller or test; the only same-named use (`HostConfigurationLayering`) is `Microsoft.Extensions.Configuration.IConfigurationProvider`. | Removed (2026-12-14 "decide with `ServiceRegistry`" item). |
| `src/Meridian.Application/Services/ServiceRegistry.cs` (`ServiceRegistry`, `ServiceRegistryExtensions`, `ServiceInfo`, `ServiceCategory`) | A service-locator registry parallel to `Microsoft.Extensions.DependencyInjection`; never constructed or registered. | Removed (2026-12-07 ADR-001 item). Composition stays in `ServiceCompositionRoot`. |
| `src/Meridian.Infrastructure/Shared/ISymbolStateStore.cs` (`ISymbolStateStore<T>`, `SymbolStateStore<T>`, `ExpiringSymbolStateStore<T>`, `TimestampedState<T>`) | Generic symbol-keyed state store that no collector, provider or service adopted. | Removed (2026-12-07 ADR-001 item). |
| `DocumentedContractAttribute` (`Meridian.ProviderSdk`) | Never applied; no tool reads it. | Removed (2026-12-08 candidate). `ImplementsAdrAttribute` stays. |
| `ConflictStrategy` (`Meridian.Storage`) | No member, column or serializer typed as it. | Removed. `docs/architecture/storage-design.md` now labels the conflict-resolution snippet as an unimplemented design sketch. |
| Five identical single-tenant guards: `Tenant(string)` on `IntercompanyRateFixingStoreRules`, `IntercompanyObligationHorizonStoreRules`, `IntercompanyConfirmationClosePolicyStoreRules`, `IntercompanyAccrualScheduleStoreRules`, and the private copy in `IntercompanyObligationHorizonService` | Byte-identical security checks (refuse blank and `all`, then trim and lower-case) maintained in five places across the file and PostgreSQL stores. | Consolidated into `Meridian.Storage.Ledger.IntercompanyTenantScope.RequireSingle`; all 22 call sites migrated. `IntercompanyTenantScopeTests` pins the shared behaviour. |
| Identical private `ParseId` (5) and `Date` (4) parsers in `src/Meridian.Ui.Services/Services/Accounting/Intercompany*Workspace.cs` | Copies of the same trimmed GUID and `yyyy-MM-dd` parsing and error text. | Consolidated into internal `IntercompanyWorkspaceInput`; `IntercompanyWorkspaceInputTests` pins messages and edge cases. |
| Five private `FormatBytes(long) => FormatHelpers.FormatBytes(bytes)` forwarders in `Meridian.Ui.Services` | Pure forwarding. | Removed; callers use `FormatHelpers.FormatBytes` directly. |

Checked and kept:

| Area | Finding | Decision |
| --- | --- | --- |
| Other intercompany `Tenant` guards (`IntercompanyRateFixingService`, `IntercompanyConfirmationClosePolicyService`, `Ui.Shared` `IntercompanyAccrualScheduleService`, `IntercompanyAccountingArrangementStoreRules`) | They do **not** refuse `all` at the service layer, or throw `ArgumentException`. Merging them would change which requests fail and with which status. | Retain. Unifying the service-layer rule is a behaviour change for a separate reviewed PR; the stores still refuse `all`. |
| `IntercompanyAgreementWorkspace.ParseId` / `Date` | Does not trim input, unlike the shared helper. | Retain; adopting the helper would accept padded input, a small behaviour change. |
| Public `StorageAnalyticsService.FormatBytes`, `StorageServiceBase.FormatBytes` | Public, called by WPF and tests. | Retain until a Windows-validated change. |
| `ICarryForecastOverlay`, `CarryTradeBacktestStrategy` | Received a 2026-12-12 correction (strategy-source risk G3), so the strategy is maintained rather than abandoned. | Retain; owner decision whether to expose it. |
| `FileShadowProjectionWriter`, `IShadowProjectionWriter` | `DomainCutoverModeConfig.ShadowWritesEnabled` is a configuration switch for the cutover seam. | Retain as the documented cutover seam. |
| `scripts/dev/screenshot_diff_report.py`, `scripts/dev/screenshot_workflow_plan.py` | Referenced only by their own tests. | Candidates; owner decision with the screenshot-capture workflows. |
| `Meridian.Ui.Shared.Services.BackfillCoordinator` | All 20 members forward to the Application coordinator; about ten endpoint consumers. | Removed 2026-12-23; see the pass below. |

### 2026-12-20 second pass: one owner for three duplicated safety and mapping rules

Baseline `ead94e59`. Candidates came from a scan for static helpers with identical bodies in more
than one file (113 groups) and three read-only audits (error handling, configuration and project
references, build tooling and tests). No file below is changed by any of the 15 open pull requests.

| Area | Finding | Cleanup decision |
| --- | --- | --- |
| PostgreSQL schema, table and column name checks | The rule that makes an interpolated identifier safe was written about thirty times: seven identical `ValidateIdentifier` / `ValidateDatabaseIdentifier` methods serving eleven stores under `Storage/Reporting`, the migration runner, two schema validators, and fourteen `Regex.IsMatch(schema, "^[a-zA-Z_][a-zA-Z0-9_]*$")` calls. The regular expressions also accept a trailing line break, because `$` matches before one. | Consolidated into `Meridian.Storage.PostgresIdentifier` (`IsValid`, `Require`); 28 files migrated. Stores that threw their own message keep it. The fourteen former regex sites now reject a trailing line break. `PostgresReportingReconciliationEvidenceStore` now reports the schema with the standard message and the `Schema` parameter name. `PostgresIdentifierTests` pins the rule and `PostgresIdentifierRatchetTests` fails when a PostgreSQL source file outside its allowed set spells the rule in one of the forms found so far (it does not see a second copy inside an allowed file, or a new spelling). |
| `ValidateLegacyReceipt`, `ComputeLegacyReceiptHash`, `RequireLegacyText`, `RequireLegacyHash` | 132 identical lines in `PostgresReportingReconciliationEvidenceStore` and the file-backed `ReportingReconciliationEvidenceStore`: two copies of the hash that decides whether a retained v1 reconciliation receipt is intact. | Consolidated into `Meridian.Storage.Reporting.LegacyReportingReconciliationEvidenceValidation`. The hash input is unchanged; `LegacyReportingReconciliationEvidenceValidationTests` freezes one v1 vector. |
| Provider-integration field mapping (`ApplyTransform`, `MapEnum`, `MapRecord`, `ResolveMappedValue`, `ReadJsonString`, `ExtractRecords`, `SetJsonPath`, `HasJsonPath`, `NormalizeSourcePath`) | Two to four copies each across the manual CSV dry run, the REST dry run, quarantine replay and sync orchestration. The copies had drifted: replay applied `trimUppercase` / `trimLowercase`, both dry runs passed the value through unchanged. | The transform table is `ProviderIntegrationFieldTransforms.Apply`; JSON reading and record mapping are `ProviderIntegrationJsonMapping`. Both dry runs now apply the two aliases, as replay already did. `ProviderIntegrationJsonMappingTests` pins the table. |
| `src/Meridian.FSharp/Domain/AccountStatements.fs`, `src/Meridian.FSharp/Interop.AccountDetails.fs`, `tests/Meridian.FSharp.Tests/AccountDetailsTests.fs` | None is listed in its `.fsproj`, so none was ever compiled; the test file does not compile when it is listed. No C#, F#, XAML or doc reference. | Removed. |
| `tests/setup-script-tests.md`, `tests/scripts/setup-verification.sh` | A March 2026 test report (SDK 9.0, an old checkout path) and the shell script only it mentions. No lane runs the script; `test_ai_setup_dotnet_channel.py` covers the setup script. | Removed. |

Checked and kept:

| Area | Finding | Decision |
| --- | --- | --- |
| `ValidateIdentifier` in `PostgresLedgerJournalStore`, `PostgresAccountingConfigurationStore`, `PostgresLedgerCurrencyBackfill`, `PostgresFundProfileTenancyRegistry`, `PostgresOperationsContinuityStore` | They throw `InvalidOperationException` and accept a leading digit. | Retain; listed in the ratchet's allowed set. Moving them changes the exception type callers see. |
| `PostgresAssetOperationsProjectionStore.IsValidIdentifier` | Uses `char.IsLetter` / `char.IsLetterOrDigit`, so it accepts non-ASCII letters that the migration runner refuses. | Retain; narrowing it rejects names it accepts today. Candidate for a reviewed change. |
| `PostgresReconciliationBreakQueueStateStore.SchemaPattern`, `SecurityTermsProjectionRegistry.SafeIdentifier` | Stricter rules (lower case only; a 63-character cap). `Meridian.Strategies` does not reference `Meridian.Storage`. | Retain. |
| CSV `MapRecord` / `ResolveMappedValue` in `ProviderIntegrationDryRunService` | Maps columns, not JSON paths, and words its issue for columns. | Retain; it shares the transform table and the target writer. |
| `ProviderIntegrationSchemaDriftService` path reader, `ProviderIntegrationMappedRecordIdentity.ReadJsonString` | Wildcard fan-out and a `JsonObject` reader: different behavior on purpose. | Retain. |
| An unlisted transform name (for example `parseDecimal`, which `provider-integration-manifest-runtime.md` uses in its sketch) | Passed through unchanged on every path, with no issue recorded. | Retain and pin with a test. Rejecting unknown names at manifest setup is a behavior change for its own PR. |

Deferred candidates from the audits (not changed here):

| Area | Finding |
| --- | --- |
| `build/scripts/ci/check-test-skip-register.py` | The lexer loses its place after an interpolated string whose `{...}` hole contains a string literal, so it reports 23 of 24 `Skip =` sites. The missed one is the `SecurityMasterDatabaseTheoryAttribute` copy in `SecurityMasterTermsFormatBackfillMigrationTests.cs`. CI governance: needs owner review. |
| `build/scripts/**/tests` | 28 of 31 Python test modules there run in no lane; `run-script-tests.py` discovers only `tests/scripts`. Open since the 2026-12-07 review. |
| `config/appsettings.schema.json` | The root is closed (`additionalProperties: false`) but about twenty bound sections are not declared, among them `Execution`, `QuantScript`, `PaperTrading:StockSplits` and `Connectivity:FixDropCopy`, so editors flag valid configuration. The sample's `Settings` block is read by no code. |
| Environment name resolution | Five sites resolve the environment with three different precedence orders over `ASPNETCORE_ENVIRONMENT`, `DOTNET_ENVIRONMENT` and `MDC_ENVIRONMENT`. |
| Provider credential variables | Historical and corporate-action providers for the same vendor accept different alias lists (Tiingo, TwelveData, AlphaVantage, Finnhub, Alpaca, Polygon). |
| Cancellation reported as a result | `StorageCatalogService.ScanDirectoryAsync`, `LeanAutoExportService`, `AnalysisExportService` preview, `LifecyclePolicyEngine`, `TierMigrationService`, `DataGapRepair`, `PreflightChecker`, `ManifestService`, `StorageAnalyticsService`. Each changes what a caller observes on cancellation. |
| `Polly` in `Meridian.Application`, `Microsoft.AspNetCore.OpenApi` in `Meridian.Ui.Shared` and `Meridian` | Done in the 2026-12-21 pass. |
| Five `benchmarks/*` probe projects | Outside `Meridian.sln` and built by no workflow. |
| Duplicate make targets | Done in the 2026-12-21 pass. |
| Reporting helpers in `Meridian.Ui.Shared` | Grid checks and snapshot JSON guards done in the 2026-12-21 pass. The strategy-briefing formatters shared by the web endpoint and the WPF service remain (Windows build needed). |

### 2026-12-21 pass: one owner for report-writer grid checks, and unused package references

Baseline `151dd36b`. Candidates came from the deferred list of the 2026-12-20 second pass. No file
below is changed by any of the 28 open pull requests; five Dependabot PRs edit other lines of
`Directory.Packages.props`.

| Area | Finding | Cleanup decision |
| --- | --- | --- |
| Fallback report-writer grid checks: `ResolveReportWriterGridValidationChecks` in `ReportingScheduleService`, `ReportingRunCommandService`, `ReportPackRunReadService` and `ReportPackDeliveryService` (with its `BuildReportWriterGridValidationChecks`), and `ReportWriterGridArtifactService.BuildValidationChecks` | Five copies of the row-count, column-dictionary, source-field-lineage and warnings checks used when a retained grid has none of its own. They had drifted: pack delivery, like `ReportWriterGridEngine`, compared the retained data dictionary with the rendered columns; the other four always reported "covers N of N", Passed. | Consolidated into internal `Meridian.Ui.Shared.Services.ReportWriterGridValidation` (`ResolveChecks`, `BuildFallbackChecks`). The kept rule is the engine and pack-delivery one, so the four other paths now report `Failed` for a grid retained without checks whose data dictionary has a different entry count from its rendered columns. The engine sets both together, so no grid it renders reaches this branch. `ReportWriterGridValidationTests` pins the checks; `ReportWriterGridValidationRatchetTests` fails if another `Meridian.Ui.Shared` file spells the `column-dictionary` check. |
| `BuildGeneratedGridValidationSummary` (4 identical copies) and `ExtractReportWriterGridId` (3) in the same services | Identical text. | Moved to `ReportWriterGridValidation.Summarize` and `ExtractGridId`. |
| `EnsureLegacyRootShape`, `TryGetPropertyIgnoreCase`, `EnsureNoDuplicateProperties` in `ReportingRunStore` and `ReportingScheduleStore` | Two identical copies of the checks that refuse an ambiguous snapshot or a v1 snapshot with an unexpected root. | Consolidated into internal `ReportingSnapshotJson`; messages and exception type unchanged. `ReportingSnapshotJsonTests` pins them. |
| `Polly` in `Meridian.Application`; `Microsoft.AspNetCore.OpenApi` in `Meridian.Ui.Shared` and `Meridian` | No type from either package is used in those projects (`Microsoft.OpenApi` types in `UiServer` come through `Swashbuckle.AspNetCore`; the `OpenApiOperation` in `Meridian.Platform` is its own class). `Polly` still reaches `Meridian.Application` through `Meridian.Infrastructure`. | References removed; the now-unused `Microsoft.AspNetCore.OpenApi` central version is removed. That package had raised `Microsoft.OpenApi` (used by Swashbuckle and `UiServer`) to 2.13.0, while Swashbuckle alone asks for 2.7.5, so `Microsoft.OpenApi` 2.13.0 is now pinned centrally to keep the resolved version unchanged. The opt-in `build/nuget-locks` baselines are left for the next reviewed regeneration (they already predate the 10.0.16 versions). |
| `make doctor-fix`, `make diagnose-build`, `make collect-debug-minimal`; `make docker` | `doctor-fix` printed "not yet implemented" and ran `doctor`; `collect-debug-minimal` promised a bundle without config or logs but ran `collect-debug`; `diagnose-build` repeated `diagnose`. `docker` repeated the `install-docker` recipe. | The three misleading targets are removed. `docker` stays (the compose file tells readers to run it) as a prerequisite-only alias of `install-docker`. |

Deferred, unchanged:

| Area | Finding |
| --- | --- |
| `build/scripts/ci/check-test-skip-register.py` lexer | Still open; fixing it inventories one more skipped test, which then needs a register entry. CI governance: owner review. |
| Report-writer data dictionary builders | `ReportWriterGridArtifactService.BuildDataDictionary` and `ReportPackDeliveryService.BuildReportWriterGridDataDictionaryField` are two more copies of the engine's dictionary builder. Only the engine types metric and formula columns as `decimal`, and the three word field descriptions differently, so unifying them changes exported dictionary rows. |
| Strategy-briefing formatters shared by the web endpoint and the WPF service | Needs a Windows build. |

### 2026-12-21 second pass: shared rollout rules, small duplicate helpers and unrun script suites

Baseline `d9348c87`. The first 2026-12-21 pass is pull request #4549 (report-writer grid checks,
unused package references, make targets); nothing below repeats it. Candidates came from a rerun
of the identical-static-helper scan (310 groups across `src`) and from running the Python suites
that no lane discovered.

| Area | Finding | Cleanup decision |
| --- | --- | --- |
| `MissingCanonicalProductionDimensions` | 93 identical lines in `AccountingMigrationRunArtifactStore` (refuses to retain a certified dimensional backfill without full coverage) and `AccountingProductionReadinessService` (reports the same gap for retained artifacts). Two copies of the list of eighteen canonical production dimensions. | Consolidated into `Meridian.Ui.Shared.Services.AccountingMigrationRolloutRules`. Names, order and messages are unchanged; `AccountingMigrationRolloutRulesTests` pins them. |
| `MigrationKindCode` | Two identical copies (readiness and run execution) of the code retained in issue codes, run identifiers and `evidence://migration/...` references. | `AccountingMigrationRolloutRules.KindCode`. The test pins each code and fails when a new kind has no explicit code. |
| `NormalizeLimit`, `DefaultRecentRunLimit`, `MaxRecentRunLimit` | Four identical copies in the provider-integration monitoring, staging-review, quarantine-review and identity-preview services. | `ProviderIntegrationRecentRunLimit` (`Default`, `Max`, `Normalize`). |
| `UniqueSheetName`, `SanitizeSheetName` | Identical in `ClientGradeReportRenderer` and `FinancialReportDocumentRenderer`. | `Meridian.Documents.ExcelSheetNames`; `ExcelSheetNamesTests` pins the 31-character rule. |
| `TryResolveFundProfileIdFromFundEventId` | Identical in `EvidenceSubjectResolver` and `PrivateCapitalFundEventEvidenceContributor`. | Moved to the existing `EvidenceContributionHelpers`. |
| `GetArgValue` | Private copies in `DeploymentContext` and `StartupSummary` beside the public `CliModeResolver.GetArgValue` in the same folder. | Both call `CliModeResolver.GetArgValue`. |
| `build/scripts/tests`, `build/scripts/docs/tests`, `build/scripts/ai/tests` | Of 30 Python test modules (298 tests), 28 ran in no lane: `run-script-tests.py` discovered only `tests/scripts`, and two workflows each run one module by name. Open since the 2026-12-07 review. Run by hand, two tests failed: seven dated plan and review documents had no row in their owning register. | `run-script-tests.py` now visits the three directories after `tests/scripts`, each through a fresh runner process because four module names repeat. Two of the 30 modules are written for pytest, which the lane does not install: the runner names them and prints them on every run instead of running them. `test_validate_budget` is run by the pipeline-benchmark workflow; `test_audit_provider_integration_actors` still runs in no lane. `test_run_script_tests.py` fails when a `tests` directory under `build/` is outside the lane. The seven rows are added to `docs/engineering/blueprints/README.md` and `docs/product/review-history.md`. This adds checks to the `verify-workflows` lane: a CI change for owner review. |
| `AccountingReportPackageService.EvidenceReferencesReportIdentifier` | Found by review of the boundary matchers: this copy of `IsEvidenceTokenBoundary` had no guard for an index before the start, so an evidence link that begins with the package, certification or period identifier read `reference[-1]` and threw `IndexOutOfRangeException`. The copies in `ManualJournalEntryWorkbenchService` and `AccountingSystemIntegrationService` have the guard. | Fixed: the start of the link is a boundary. `AccountingReportPackageEvidenceIdentifierTests` covers it. |
| `.agents/skills/fluentassertions/` | FluentAssertions 8.12.1 copies its own agent skill into the checkout on every local build (its `buildTransitive` target skips build servers). `check-ai-inventory` then reports drift and `regen` fails locally. | `Directory.Build.props` sets the package's documented opt-out, `FluentAssertionsSkill=false`. |

`SharedRuleOwnershipRatchetTests` fails when a source file other than the owner declares one of
the removed helpers again under its old name. Like the PostgreSQL identifier ratchet it is a
tripwire for the spellings found so far, not a proof: the same rule under a new name passes.

Checked and kept:

| Area | Finding | Decision |
| --- | --- | --- |
| `MigrationKindLabel` in the same two services | The copies differ: readiness says "Ledger-book migration scope" and "Close and reporting evidence migration", run execution says "Ledger-book scope" and "Close and reporting evidence". | Retain both; each is display text for its own message. |
| `ReferencesScopedValue` / `IsEvidenceTokenBoundary` | Six matchers decide whether an evidence link names a scope value. The loop is identical in `AccountingMigrationRunArtifactStore`, `AccountingReportPackageService` and `AccountingPostingCandidatePostService`, but the boundary sets are not: the posting service does not treat `:` as the end of a value, `ManualJournalEntryWorkbenchService` and `AccountingMigrationRunExecutionService` also accept `=`, and `AccountingSystemIntegrationService` uses a different search. | Retain. One shared matcher changes which evidence links a posting or certification accepts. Candidate for a reviewed accounting change that first decides the boundary set. |
| `FirstNonEmpty` in five corporate-action providers | Finnhub, Nasdaq Data Link and Twelve Data trim the value; Alpha Vantage and Tiingo return it untrimmed. | Retain; merging changes parsed provider values. |
| `EnsureEnvironmentDefaults` in seven `*Startup` classes (an eighth, `DirectLendingStartup`, also calls the Security Master one) | Six lines each that default one schema variable. | Retain; a shared helper saves little and hides which variable each domain owns. |
| `BuildUniqueSheetNames` / `SanitizeSheetName` in `Meridian.Ledger.BuiltInLedgerReportBinaryRenderer` | A third copy of the worksheet-name rule, one layer below `Meridian.Documents`. `XlsxWorkbookWriter.SanitizeSheetName` in `Meridian.Storage` is a different variant. | Deferred: one owner means a public type in `Meridian.Ledger` or a new friend assembly. |
| Structured-export helpers in `FundOperationsWorkspaceReadService.StructuredExports` and `ReportPackRunReadService` | `BuildStructuredExportValidationChecks`, `ComputeStructuredExportRowHash`, `ResolveStructuredExportRowKey` and `BuildStructuredRow` are identical pairs. | Deferred: pull request #4549 edits `ReportPackRunReadService`. Take after it lands. |

Sharper detail on a deferred item:

| Area | Finding |
| --- | --- |
| Environment name resolution | Ten sites, not five. `HostStartup`, `ProductionServiceRegistrationPolicy.IsProductionEnvironment` and `NyseCredentialAccessPolicy` read `ASPNETCORE_ENVIRONMENT` first; `StorageFeatureRegistration.IsInMemoryGovernanceProfileEnabled` and `DemoWorkspaceCli` read `DOTNET_ENVIRONMENT` first; `ConfigurationResolutionRules` and `DeploymentContext` read `MDC_ENVIRONMENT` then `DOTNET_ENVIRONMENT`; `UserProfileRegistry` and `FileProviderCredentialStore` accept either variable saying Development or Test; the WPF fallback host reads `DOTNET_ENVIRONMENT` only. With `DOTNET_ENVIRONMENT=Development` and `ASPNETCORE_ENVIRONMENT=Production` the host environment is Production and `IsProductionEnvironment` is true, while the in-memory governance opt-in check and the two development-like checks see Development. Not traced: what each permissive answer then allows. These are fail-closed security decisions, so unifying them needs owner review and is not cleanup. |

### 2026-12-21 third pass: one owner for two order rules, and the test-only fill model

Baseline `a466050f`. An architectural-subtraction review of strategy, backtest, portfolio, order and
execution code. Candidates came from a scan for identical helper bodies and inlined status sets, and
a whole-word reference index over C#, F#, XAML, TypeScript, JSON and docs. No file below adds a use
of a removed name on any open pull request. No booked amount, order decision, serialized
contract or persisted value changes.

| Area | Finding | Cleanup decision |
| --- | --- | --- |
| "Working order" status set (`PendingNew`, `Accepted`, `PartiallyFilled`, `PendingCancel`) | Written out five times: `OrderManagementSystem.GetOpenOrders`, the kill-switch sweep targets, the reducing-order reservation sum and two filters in `BrokerOrderSweep`. A sixth site in `BrokerageExecutionReconciliationService` spelled the same four plus `Cancelled` and `Expired`. `OrderStatusFacts` owned only the terminal set. | Consolidated into `OrderStatusFacts.IsWorking`. The reconciliation filter is now `IsWorking` or cancelled or expired. `SharedOrderRulesTests` classifies all nine statuses by hand and fails when the enum grows. |
| Non-positive contract multiplier valued as 1 | `m > 0m ? m : 1m` in nine places across margin, risk sizing, trade gross value, the position tracker, session TCA, live run metrics and the aggregate exposure read models. | Consolidated into `ContractSizing.MultiplierOrOne` in `Meridian.Execution.Sdk`. Only the scalar floor moved; each caller keeps its own multiplication order. `SharedOrderRulesTests` holds hand-calculated option, future and outright gross values. |
| `ExecutionFill`, `FillType`, `PaperSessionPersistenceService.RecordPaperFillAsync` | A second fill model beside `ExecutionReport`, with a conversion method on the persisted paper-session service that only tests called. The conversion ignored `FillType`, so a `Commission` or `Dividend` fill would have been booked as a trade. Nothing serialized or stored the type. | Removed. The 14 test sites build the same report through `tests/Shared/Execution/PaperFillReports.Trade` and call `RecordFillAsync`. |
| `IsCoveredCallStrategy` and its two constants in `StrategyRunReadService` | A copy of `StrategyRunRepositoryVisibility.IsCoveredCall`, which already says visibility and promotion ask the same question. | Removed; the read service calls the owner. |
| `RequireTerminalOutcome` in `LiveStrategyRunSession` and `StrategyLifecycleManager`; `RetainedScopeOf` in `StrategyRunReviewService` and `StrategyDeploymentDraftService` | Two pairs of identical private helpers. | One copy each, on `StrategyRunStore` and `StrategyRunRepositoryVisibility`. |
| Private forwarders: `StrategyRunReadService.MapStatus` and `GetLastUpdatedAt`, `StrategyRunStore.ComputeRealismBoundInputHash`, `WalkForwardService.FormatParameterLabel` | Each only called the same-named method on its owner. The store's copy carried two contradicting summaries. | Removed; callers name the owner. |
| `BacktestEngine.ApplyCorporateActionPlanAsync`, `OrderAuditMetadata.BuildRiskWarningsAuditMetadata`, `SecurityMasterAccountingEventSourceAdapter.ResolveAccountId`, `FillProcessingProgress.CumulativeFilledQuantity` | Internal or private members with no caller in `src`, `tests`, `benchmarks` or `tools`. `ResolveAccountId` would have returned `"unscoped-account"` as a fallback. | Removed. |

Checked and kept:

| Area | Finding | Decision |
| --- | --- | --- |
| `OrderManagementSystem.GetCompletedOrders` | Terminal statuses plus `PartiallyFilled`, so a partially filled order is in both the open and the completed list. | Retain. Narrowing it changes what the blotter and the brokerage sync read; needs its own reviewed change. |
| `OrderManagementSystem.KillSwitch` reducing-order sum | Uses `Math.Abs(Quantity - FilledQuantity)`; the other remaining-quantity computations clamp at zero, so an over-filled order counts as remaining only here. | Retain; unifying it changes a kill-switch close-only decision. |
| Multiplier checks in `PaperPosition`, `PaperTradingPortfolio` and `LedgerPostingConsumer` | They refuse a non-positive multiplier or use the raw value. | Retain. Booking must not value through a missing multiplier. |
| Alpaca order-status mapping | The REST path (`MapAlpacaStatus`) and the trade-updates stream map `pending_new`, `pending_cancel` and unknown values differently (`PendingNew` / `PendingCancel` against `Accepted`). | Candidate for a reviewed behaviour change, not a merge. |
| Alpaca and Robinhood side parsing | Some sites compare `"sell"` case-sensitively, others ignore case; an upper-case value reads as a buy at the former. | Candidate for a reviewed behaviour change. |
| `LinearAccountStressModel` OCC option-symbol regular expression | Accepts digits in the root; `SecurityIdentifierNormalizer` does not. | Candidate; decides whether an adjusted option is stressed as an option. |
| `PostSimulationTcaReporter` and `SessionTcaReporter` | Share constants, the median block and the commission-bps formula, but backtest notional has no multiplier or face-value scaling and session commission is nullable. | Retain as two reporters. The three shared pieces could move once `Meridian.Execution` and `Meridian.Backtesting` have a common owner for them. |
| Strategy Designer expressions (`DesignerExpression`) and composed-strategy expressions (`StrategyExpression`) | Two expression languages. The designer grammar is closed and decimal so documents can reach live execution without script isolation; the composed grammar has functions, series and missing values. | Retain. |
| `BaseBrokerageGateway` | No production subclass; its reconnect loop has no caller. Cited by the open-source acquisition plan. | Owner decision. |
| `PositionSyncOptions.MaxConsecutiveFailures`, `BackOffInterval` | Describe a back-off that no code applies. | Candidate; public options. |
| `IExternalStatementSource`, `NullExternalStatementSource`, `ExternalStatementReconciliationSourceAdapter` | A forwarding adapter over a seam whose only implementation returns nothing. | Candidate; it is the plug-in point for a statement provider. |
| `RiskEscalationQueueService.JoinTokens` | Public forwarder to `RiskEscalationMetadata.JoinTokens` with two source callers and six test callers. | Candidate. |

### 2026-12-22 pass: one strategy-run scope, one visible-run lookup and three shared rules

Baseline `a10961a2`. A second architectural-subtraction review of strategy, backtest, portfolio,
order and execution code. Candidates came from a rerun of the identical-method-body scan, a read of
every performance and order-quantity calculation, and a whole-word reference index over C#, F#,
XAML, TypeScript, JSON and docs. None of the 14 open pull requests changes `src/Meridian.Strategies`
or adds a use of a removed name. No booked amount, order decision, visibility decision, serialized
contract or persisted value changes.

| Area | Finding | Cleanup decision |
| --- | --- | --- |
| `StrategyRunRepositoryScope` and `StrategyRunReadScope` | Two public records in `Meridian.Strategies` with the same two fields (`TenantId`, `CompanyId`) and the same fail-closed meaning. Eleven sites copied one into the other (`new StrategyRunRepositoryScope(scope.TenantId, scope.CompanyId)`, two private `ToRepositoryScope` helpers, and `ResolveDesignerScope` in the workstation endpoints, which 40 routes called). Neither was serialized or stored. | Merged into `StrategyRunReadScope`, now in its own file with the fail-closed rule in its remarks. The copies and both helpers are gone; the 40 routes call `ResolveStrategyRunReadScope`. Conversions from a retained scope key or a tenant context stay: those change type. See the 2026-12-22 note in `docs/reference/contract-compatibility-matrix.md`. |
| `GetVisibleRunAsync` | Five private copies (`StrategyRunReviewService`, `StrategyDeploymentDraftService`, `InvestmentThesisService`, `StrategyVersionDiffService`, `StrategyRunResearchComparisonService`) of "read the run, return it only if this scope may see it", plus the same two lines inline in `StrategyRunReadService`, `StrategyRunReviewQueueService` and `StrategyRevisionAssessmentService`. A tenant-isolation rule with eight spellings. | One internal extension, `StrategyRunRepositoryVisibility.GetVisibleRunAsync`, beside `IsVisible`. `StrategyRunReadService.IsVisibleWithoutScope` / `IsVisibleToScope` and the queue service's `IsVisible` wrapper are removed; callers name the owner. `StrategyRunVisibleLookupTests` pins 28 scope and run combinations by hand, including that a foreign run reads the same as a missing one. |
| Unfilled order quantity, `Math.Max(0m, quantity - filled)` | Six identical sites: the intervention preview, the amendment book, the amendment risk probe, covered-sale availability, brokerage recovery and the live portfolio sync. | `OrderQuantities.Unfilled` in `Meridian.Execution.Sdk`. `SharedOrderRulesTests` holds hand-written cases, including an over-fill and the spelling of zero. |
| Compound annual growth of a run | `BacktestMetricsEngine` and `LiveRunMetricsTracker` each raised `1 + totalReturn` to `1 / years`, reported a total loss as -100% and capped at `1e12`; a comment on `ReportedReturn` said the cap "matches the live-run tracker". | `PerformanceStatistics.AnnualizedReturn` and `MaxReportedReturn` in `Meridian.FSharp.Trading`. Each caller still measures `years` its own way (snapshot dates, session time). The two differed only on a not-a-number result (0 against the cap), which a positive base and a positive exponent cannot produce. `AnnualizedReturnRuleTests` holds hand-worked values. |
| `OrderAuthorityMetadata.Submitter` | A private copy of `OrderAuthorityResolver.Root`: the walk from an escalation release back to the authority the order was parked with. | Removed; the metadata writer calls `Root`. A test covers a release of a re-parked release. |

`SharedRuleOwnershipRatchetTests` has an entry for each of the five.

Checked and kept:

| Area | Finding | Decision |
| --- | --- | --- |
| Unfilled quantity in `ExecutionJournal.ExecutionQuality` and four sites in `IBBrokerageGateway` | Written `Math.Max(quantity - filled, 0m)`. `Math.Max` returns its first argument on a tie, so a fully filled `100.00` order yields `0.00` here and `0` from the shared rule. The journal retains the value and the adapter reports it as leaves quantity. | Retain. Equal in value, not in spelling. |
| `AggregatePortfolioExposureProvider` working quantity, `RiskRules.workingQuantity`, `CancelIncidents`, `Backtesting.Sdk.Order.RemainingQuantity` | Absolute values without a floor, a nullable "unknown", and a signed `long`. | Retain; each answers a different question. |
| `ExecutionJournal.OriginalAuthority` | The same walk as `OrderAuthorityResolver.Root`, over `OrderSubmissionAuthorityRecord`, the retained form of an authority. | Retain. A different type; sharing the walk needs an interface over the live and the retained authority. |
| `StrategyRunRepositoryScopeKey` | A third tenant and company pair, but both parts are required and trimmed: it is the comparison key, not the request. | Retain. |
| `PromotionService.IsVisibleToPromotionScope` | Stricter than `IsVisible`: a scoped caller may not promote a legacy unscoped run. | Retain as a separate rule. |
| Order side, type, time-in-force and status enums in `Execution.Sdk`, `Backtesting.Sdk` and `Backtesting.Interop` | Only the two `TimeInForce` enums have the same members. The live order type has nine values against four, and the status enums describe different lifecycles. | Retain. Simulation, live execution and the engine-neutral scenario are separate vocabularies. |
| Sharpe, Sortino and volatility in `QuantScript.StatisticsEngine`, `OptionsOverwriteMetricsCalculator`, `WalkForward.fs` | Different annualisation (252 against 365), sample against population deviation, and different answers with no downside. | Retain. |
| Maximum drawdown in `StrategyBuilderDiscoveryMetrics`, `StatisticsEngine`, `RiskRuleRuntimeService` | Negative results, compounded returns or a moving baseline; not `PerformanceStatistics.MaxDrawdown`. | Retain. |

Candidates found, not acted on:

| Area | Finding |
| --- | --- |
| Median of a sorted list | Six `double` copies (both TCA reporters, discovery liquidity, the composed-strategy vocabulary and reports) and two `decimal` copies in the preferred-stock strategies. They disagree on an empty input (0, null, throw), and `Meridian.Backtesting.Sdk` cannot see `Meridian.FSharp.Trading`. |
| Commission rate in basis points | The same expression four times in each TCA reporter; the inputs differ (see the 2026-12-21 third pass). |
| Symbol concentration percent | `RiskRules.concentrationPercent` (private, enforced) and `RiskRuleRuntimeService` (displayed) each compute `exposure / portfolioValue * 100`. |
| Weighted average cost | `AggregatePortfolioService` and `WorkstationEndpoints.PortfolioAggregation`; the endpoint's comment says it repeats the service's arithmetic. |
| `OptionsOverwriteMetricsCalculator.Drawdown`, `DecisionStudy` path drawdown | Same amounts as `PerformanceStatistics.MaxDrawdown`; the first needs a project reference the SDK does not have. |
| `RegTMarginOptions` | Bound from `Execution:Margin:RegT` by the host, read only by a constructor that only a test calls; the paper book builds `RegTMarginModel` with defaults. Remove the binding or wire it: an owner decision, and the README says the rates are configurable. |
| `IReconciliationCaseWorkflowService`, `IShadowBookValuationService`, `IWalkForwardService` | One implementation each, no test double; the first is constructed directly by its only consumer and the last is no longer registered anywhere (2026-12-24). |
| KillSwitch reducing-order sum | Still counts an over-filled order's excess as remaining (2026-12-21 third pass). No test pins it. |

### 2026-12-22 second pass: the four high-confidence candidates of the first

Same baseline and pull request (#4610) as the pass above. Each item was a candidate there. No open
pull request adds a use of a removed name. No order decision, stored record or lock behaviour
changes.

| Area | Finding | Cleanup decision |
| --- | --- | --- |
| `CancelAtGatewayAsync` | The same private method in `OrderManagementSystem.Cancellation` and `BrokerOrderSweep`: cancel through `IExplicitOrderCancellationGateway` when the gateway has it, otherwise pass the bare identifier value. | One internal extension, `ExecutionGatewayCancellation.CancelByIdentifierAsync`. `ExecutionGatewayCancellationTests` covers both gateway kinds and both identifier kinds. |
| Reconciliation mutation lease | Three identical loops in `FileReconciliationBreakQueueStateStore`, `FileReconciliationRunRepository` and `ReconciliationGovernanceService`: open the lock file exclusively, retry every 25 ms, no time limit. | `ReconciliationMutationLease.AcquireAsync(lockPath, ct)`. The state store keeps its `IReconciliationBreakQueueStateStore.AcquireMutationLeaseAsync` member and calls it. `StrategyFileSeamTests` covers exclusion, release and cancellation. |
| `OpenHistory` / `HistoryIsAbsent` | Identical in `JsonlStrategyRunReviewStore` and `JsonlStrategyDeploymentDraftStore`: only a missing file or directory is an empty store. | `JsonlHistoryFile.OpenOrNull` and `IsAbsent`. `StrategyFileSeamTests` covers a missing file, a missing directory, a readable history and one that exists but cannot be opened. The two stores keep their own load and append code, which differ in record type and validity checks. |
| `StrategyRunReadService.GetActiveRunsAsync`, `GetRunsByModeAsync` | Public, with no caller in C#, F#, XAML, TypeScript, tests or docs (the ignored generated API reference aside). Both read runs without a tenant scope. | Removed. A scoped caller uses `GetRunsAsync(query, scope, ct)` with `Modes` or a status filter. |

Checked and kept:

| Area | Finding | Decision |
| --- | --- | --- |
| `JsonlPromotionRecordStore.AcquireAuthorityLockAsync`, `ArchiveAppendLock`, the `Meridian.Storage` `AcquireMutationLeaseAsync` helpers | Locks that time out, and the first also creates its directory. | Retain; not the untimed reconciliation lease. |
| 25 ms retry loops in `BrokerActivityImportService`, `FileEntityLifecycleStore` and `PaperSessionDailyReconciliationStore` | Similar shape in three other projects; not compared line by line. | Candidate. |

### 2026-12-23 pass: superseded runtime infrastructure

Baseline `2d7a101e`. Earlier passes looked for unreferenced declarations and identical bodies, so they
missed files that reference only each other or their own tests. This pass walked type and
extension-method references outward from the host entry points, XAML and attribute-discovered types:
at `d48a2f10`, 152 of 5,843 C# source files were not reached. The walk is textual. It cannot see `using static`
(for example `FundStructureCommandRules` and `RecurringJournalDocumentRules` are live), so each
candidate needs its own check. No order decision, booked amount or stored record changes.

| Area | Finding | Cleanup decision |
| --- | --- | --- |
| `GracefulShutdownHandler`, `GracefulShutdownService`, `GracefulShutdownConfig` and `ShutdownContext` / `ShutdownResult` / `ShutdownProgress` / `ShutdownReason` | A second shutdown implementation that no host constructs or registers. ADR-020 allowed it to stay "for one release" as a compatibility adapter. Three agent guides and the observability guide still named it as the shutdown owner. | Removed. `ApplicationLifecycleCoordinator` and `RuntimeShutdownSequence` own shutdown; the guides now say so. |
| `ShutdownDiagnosticsService` | Registered by the host and read by `GET /api/diagnostics/metrics` and diagnostic bundles, but written only by the handler above, so both always reported `Unavailable`. | Replaced by `ShutdownSequenceDiagnosticSnapshot.FromLifecycle`, a projection of the control plane's operation and receipt. Four fields only the handler could fill are gone: `disposableComponentCount`, `callbackCount`, `duplicateRequestCount`, `lastDuplicateRequestAtUtc`. |
| `HealthCheckAggregator`, `IHealthCheckAggregator`, `IHealthCheckProvider`, `HealthCheckResult`, `AggregatedHealthReport`, `HealthSeverity` | A pluggable health model with no provider and no registration. | Removed. `RuntimeReadinessService` answers readiness and `DetailedHealthCheck` answers `/health/detailed`. |
| `HotPathBatchSerializer` | Never constructed. `DualPathEventPipeline` rebuilds each `MarketEvent` and the storage sinks serialize it. An architecture prompt drew it as a live stage. | Removed. |
| `CompositePublisher` | Never constructed. | Removed. Sink fan-out belongs to `CompositeSink`. |
| `IFlushableQueueDiagnostics`, `EventPipeline.PendingFlushItemCount` | Read only by the removed handler. | Removed. `EventPipeline.CurrentQueueSize` gives the same number. |

Checked and kept:

| Area | Finding | Decision |
| --- | --- | --- |
| `DataLineageService` | Tests only. | Retain: `storage-design.md` and PRD-102 hold it for wiring. |
| `OperationalScheduler`, `MiddleOfficeOperationsService`, `CredentialValidator` and the other test-only types listed under 2026-12-14 | Unchanged. | Owner decision, as recorded there. |
| `BadTickFilter`, `SpreadMonitor`, `ClockSkewEstimator`, `PriceContinuityChecker`, `TickSizeValidator`, `TimestampMonotonicityChecker` (about 2,900 lines) | Tests only. | Retain: held for the data-quality activation lane (2026-12-08 entry). |

Candidates found, not acted on:

| Area | Finding |
| --- | --- |
| `QuotaEnforcementService` | Tests only. Decided 2026-12-24: not connected, because it can refuse new market data or call for deleting stored data. `storage-design.md` now says quotas are not active. Removing the service and `StorageOptions.Quotas` is a later candidate. |
| `CatalogSyncSink`, `ExportVerifier` | Tests only; `Meridian.Storage` README describes the sink's behaviour as current. |
| `DataSamplingService`, `OrderBookVisualizationService`, `SymbolGroupService`, `ErrorMessages`, `ReportingStatusProjectionService` in `Meridian.Ui.Services`; WPF `TooltipService` with `TooltipContent`, `FormValidationService`, `ModelRoutingPolicyValidator` | No screen uses them. About 2,400 lines; needs a Windows build. The `Meridian.Ui.Services` types were decided in the 2026-12-25 pass; the WPF ones are still open. |
| `Microsoft.Extensions.Logging.Abstractions` in `Meridian.Domain` | No source there uses it once `CompositePublisher` is gone. Dropping it rewrites about 190 lock files, so it belongs in a dependency change. |

### 2026-12-23 second pass: shadow types beside a live implementation

Baseline `2b6855f5a`. About 140 C# type names are declared in more than one namespace. This pass
takes the ones where a second type looked like the owner of a job that another type does. Evidence:
a whole-word search over C#, F#, XAML, TypeScript, JSON, YAML, scripts and docs; a read of every DI
registration and resolution; and a check of the open pull requests for new uses. No route,
payload, stored record or ledger amount changes.

| Area | Finding | Cleanup decision |
| --- | --- | --- |
| `Meridian.Ui.Shared.Services.BackfillCoordinator` | All members forwarded to the Application coordinator. Four endpoint files needed an alias to say which one they meant. | Removed. Endpoints resolve `Meridian.Application.Backfill.BackfillCoordinator`. Hosts composed without backfill services still get one, from the same inputs, registered after the check that decides whether `WorkstationBackfillQueue` is hosted. |
| `PriorityBackfillQueue` and its request, result, statistics and event types | Built only by its own tests. `BackfillWorkerService` runs `BackfillRequestQueue`. The provider architecture page said the worker dequeued from it. | Removed with its tests. `BackfillPriority` moved unchanged to its own file: saved backfill schedules hold it. |
| `WorkstationOperationsContracts.cs` in `Meridian.Workstation.Abstractions` (13 types) | A parallel set of operations-continuity contracts. Only 13 type forwards named it. | Removed with the forwards. `Meridian.Contracts.Workstation` owns the contracts. |
| In-memory `ImmutableAuditLogService` and `ImmutableAuditEvent` in `Meridian.Ui.Shared` | Same name as the durable audit log. Registered outside Production; nothing resolved it. The compliance endpoints use `Meridian.Audit.Compliance`. | Removed. |
| WPF `Workstation/Tables` controls, the `DataWorkspaceShellViewModel` and `SettingsWorkspaceShellViewModel` stubs, and the Trading, Data and Settings definitions in `ShellNavigationCatalog.Workspaces.cs` | The first had one test and no screen; the live controls have the same names in `Workstation/Controls`. Only the unreferenced Data definition bound a stub; nothing bound the Settings one. The feature modules own the three live definitions. | Removed. |

`SharedRuleOwnershipRatchetTests` has an entry for each of the three names that crossed projects, and
the `Meridian.Ui.Shared/Services` ceiling in `UiSharedServiceGrowthRatchetTests` falls by two.

Checked and kept:

| Area | Finding | Decision |
| --- | --- | --- |
| `Meridian.Ui.Shared.Services.ConfigStore` | Looks like a wrapper over the Application store, but adds the credential-ownership write policy and a save guard. | Retain. |
| `SensitiveActionPolicyEngine` | Registered, and only a test calls it. It states who may release a payment or override an approval. | Retain; the owner decides whether to enforce it or retire it. |
| `BackfillJob.DependsOnJobIds` | A public Provider SDK member. The removed queue was the only code that dealt with job dependencies. | Retain; its comment now says the queue does not order by it. |
| `Meridian.Wpf` `WorkspaceViewModelBase` pair, `IProviderCredentialStore` pair, `RateUnitNormalizer` pair, internal `ProductionSafeImplementationAttribute` copy | Both sides are in use and they differ in behaviour, in domain or because of project layering. | Retain. |

Candidates found, not acted on:

| Area | Finding |
| --- | --- |
| `Meridian.Core.Currency.CurrencyMinorUnits` | It wraps the Contracts type of the same name and adds `OneMinorUnit`. The private tables listed here with it, in `AccountCashForecastEngine` and `Bai2StatementConnector`, were removed in December 2026. |
| `BatchOperationsService`, `SchedulingService`, `SymbolImportExportService`, `IndexSubscriptionService`, `TemplateService` in `Meridian.Application/Subscriptions` | Registered and never resolved. Schedules and templates have no other implementation, so removing them drops a capability: an owner decision. |
| Structured reporting export helpers in the fund-structure and workstation endpoints | Two identical renderers and two copies of `BuildReportAccessQueryContext`. The read-service payload helpers beside them format decimals differently, which changes exported amounts and row hashes, so only the identical parts can merge. |
| `CredentialTestingService` | Registered and never resolved. Possibly missing wiring rather than dead code. `OAuthTokenRefreshService`, listed here with it, was removed in the third pass below. |

### 2026-12-23 third pass: dormant OAuth refresh and unused provider-routing contracts

Baseline `2b6855f5`. Each name was searched as a whole word in C#, F#, XAML, TypeScript, JSON and docs.
Only the generated contract manifest and the tests listed here used them.

| Area | Finding | Cleanup decision |
| --- | --- | --- |
| `OAuthTokenRefreshService` (`Meridian.Application`) | Registered, but never resolved or started, and `RegisterProvider` had no caller, so it could not refresh anything. It was provider-wide, which production ownership rules refuse, and ADR-023 needs a refresh-propagation contract first. The WPF, QuickBooks and brokerage paths refresh their own tokens. | Removed, not wired, with its registration, the `oauth-token-refresh` HTTP client, `OAuthProviderConfig` and `OAuthRefreshResult` in `Meridian.DataIntegration`, and the two `CredentialExpirationConfig.AutoRefresh*` members only it read. |
| Tests of that service | Many proved vault durability, ownership isolation and recovery through the service. | Those now test `FileProviderCredentialStore` directly. Tests of the refresh loop, its HTTP handling and its cache are removed with it. |
| `ProviderConnectionsConfigDto` and its six member types, `RunCertificationRequest`, `ApplyProviderPresetRequest`, `Meridian.Contracts.Credentials.OAuthProviderConfig` | No route accepted or returned them. One test deserialized the first; it now reads the retained configuration. Hosts use `ProviderConnectionsConfig`. | Removed. See the 2026-12-23 note in `docs/reference/contract-compatibility-matrix.md`. |
| `StatementRunMatchingService`, `StatementRunMatchingResult`, `InternalReconciliationBook`, `IInternalReconciliationBookSource`, `EmptyInternalReconciliationBookSource` (`Meridian.FinancialOperations`) | The service's own summary called it the live statement-run matcher, but only its test file called it; the workflow uses `StatementRunMatcher`. Its `ToleranceBreached` compared the largest variance with the largest tolerance, mixing share and currency units. The book source was registered but never resolved. | Removed with its tests (reconciliation-012). `StatementRunMatcher` tests cover the live projection. |

Checked and kept:

| Area | Finding | Decision |
| --- | --- | --- |
| `OAuthRefreshService` (`Meridian.Ui.Services`), `OAuthTokenResponse` | The WPF host starts the first and deserializes the second. | Live. |
| `IOAuthTokenVault`, `IScopedOAuthTokenVault` | No production caller now, but the vault format, ownership transfer and rollback retain the token records. | Retain; ADR-023 owns them. |

### 2026-12-25 pass: desktop services that only their own tests used

Baseline `9f501e3d`. The 2026-12-23 walk worked file by file, so a service stayed "reached" when a data
type declared beside it shared a name with a live type elsewhere (`ExportProfile`, `ValidationResult`,
`IntegrityEvent`). This pass repeated it type by type for `Meridian.Ui.Services`. Evidence for each
removal: no whole-word use in C#, F#, XAML, project files or scripts outside the file and its test; no
reflection scan or registration covers the library; none of the open pull requests adds a use. No
route, payload, saved setting, ledger amount or screen changes.

| Area | Finding | Cleanup decision |
| --- | --- | --- |
| `ProviderHealthService` | Scored provider health in the client, beside `ProviderDegradationScorer` on the host. The WPF provider health page reads `StatusService` and `ConnectionService`. | Removed. |
| `AnalysisExportWizardService` | A second export writer that built CSV and SQL files in the client. The wizard page says export is unavailable until it is connected to `AnalysisExportService` in `Meridian.Storage`. | Removed. |
| `ScheduledMaintenanceService` | An in-memory schedule beside the host's `ScheduledArchiveMaintenanceService`. `W1-DATA-DEDUP-001` cited it; the item now cites the server model. | Removed. |
| `DiagnosticsService` | Repeated the four calls `AdminMaintenanceServiceBase` makes, and `DiagnosticBundleApiClient`. | Removed. The quick-check, self-test, error-code and configuration models the admin page uses moved unchanged to `AdminMaintenanceModels.cs`, with their tests. |
| `IntegrityEventsService` | Nothing recorded an event in it. | Removed. The `IntegritySeverity` enum that `ColorPalette` and the WPF `BrushRegistry` use moved to its own file. |
| `OrderBookVisualizationService`, `ArchiveBrowserService`, `SmartRecommendationsService`, `ErrorHandlingService`, `ErrorMessages`, `ReportingStatusProjectionService` | No screen, registration or caller. The order book page has its own view model. | Removed. |
| `SymbolGroupService` | No screen or caller. | Removed. `SymbolGroupsConfigDto` stays, so groups saved in a configuration file are kept when settings are saved. |
| `CircularBuffer`, `CircularBufferExtensions` | Tests only. | Removed. |
| Eight result envelopes in `ProviderOperationsResults.cs`; `FileSearchApiResponse` and `FileSearchResult` in `RetentionAssuranceModels.cs` | No use anywhere, tests included. | Removed. |

`UnreferencedServiceRatchetTests` in `Meridian.Ui.Tests` fails when a service in the library is named by
no other source file. Its short list holds the three exceptions and their reasons.

Checked and kept:

| Area | Finding | Decision |
| --- | --- | --- |
| `DataSamplingService`, `EventReplayService` | Tests only, but each is the only desktop client for a live route family, and a WPF page for it exists and is not connected yet. | Retain for WPF parity (`W8-WPF-PARITY-001`); listed in the ratchet. |

Candidates found, not acted on:

| Area | Finding |
| --- | --- |
| `Meridian.Reporting` reference in `Meridian.Ui.Services` | Its last direct user was `ReportingStatusProjectionService`. The project still arrives through `Meridian.Ui.Shared`. Dropping it rewrites lock files, so it belongs in a dependency change. |
| `MaintenanceScheduler`, `IMaintenanceScheduler` in `Meridian.Storage` (1,704-line file) | Tests only; the host runs `ScheduledArchiveMaintenanceService`. ADR-002 (historical) names both. Compare their task coverage before choosing. |
| `MetadataTagService` in `Meridian.Storage` | Tests only; `storage-design.md` and the module README describe it as current. |
| `StatementValidationService`, `FundAdministrationControlService`, `FxTranslationService` in `Meridian.FinancialOperations` | Tests only. Accounting owner decision, with `MiddleOfficeOperationsService`. |
| WPF `InfoBarService` | Tests only. Take with the other WPF candidates of 2026-12-23. |

### 2026-12-26 pass: one owner for four ledger facts

Baseline `14c4318a`. An architectural-subtraction review of strategy, portfolio, order, execution and
accounting code. Candidates came from a rerun of the identical-method-body scan, an unreferenced-type
scan and a search for inline spellings. Of the 32 open pull requests only #4733 changes a source file below (two, on other lines). No
booked amount, posting decision, serialized contract or persisted value changes.

| Area | Finding | Cleanup decision |
| --- | --- | --- |
| "Is this ledger account cash?" (an asset whose name starts with `Cash`) | Written nine times: the cash-flow statement, loan cash settlement, two checks in `AccountingPostingCommandValidator`, the posting-candidate cash flow, two three-way reconciliation readers, revaluation sources in the statement controls and the unit-register preview, with one forwarder. Three more sites tested only the name (`BookFxSettlementProjection`, `LoanAccountingProjector`, `ThreeWayAdjustmentDraftService`). A draft could pass one copy and fail the copy at posting. | `LedgerCashAccounts.IsCash` and `HasCashName` in `Meridian.Ledger`. `LoanCashSettlements.IsCash` (public) and the other copies are removed. |
| Posting-chart cash (`Cash` or `Cash (EUR)`, exact case) | The same private `IsCashLine` in `LedgerJournalInternalTransactionSource` and `BookReceiptEvidenceSource`. | `LedgerCashAccounts.IsPostingChartCash`. Kept apart from `IsCash`: they differ for `Cash Clearing`. |
| Book net assets, `TotalAssets - TotalLiabilities` | Seven sites; four of them also rebuilt the statements first. `PortfolioValuation.NetAssets` in `Meridian.FSharp.Ledger` already owned the rule and only `ShadowNavValidator` called it. | `LedgerFinancialStatements.NetAssets` (not serialized) calls the F# owner; `LedgerFinancialStatementBuilder.NetAssetsAsOf` replaces the four rebuilds. |
| Financial-account scope of a report line | Two private `MatchesFinancialAccount` copies and three inline ones, beside two private forwarders for dimensions. The copy in `LedgerStatementControlPack` read a blank account id as "no account" where the statements in the same pack read it as "every account". | `LedgerDimensionScope.MatchesFinancialAccount` and `MatchesLine`. A blank id now means every account in the control pack too. No production caller passes an account id to the pack. |
| Eastern time zone of the US equity session | The same `ResolveExchangeZone` in `ExchangeTradeDate` and `DesignerSessionClock`, although `Meridian.Strategies` already references `Meridian.Execution`. | `DesignerSessionClock.SessionDate` calls `ExchangeTradeDate.CalendarDate`, now public. The trade-date rule with its 20:00 cutoff stays separate. |

`SharedRuleOwnershipRatchetTests` has an entry for each. `LedgerSharedFactRulesTests` holds the
hand-written expectations.

Checked and kept:

| Area | Finding | Decision |
| --- | --- | --- |
| `PortfolioLedgerCashBalanceProvider.IsCashAccount`, `CanonicalDisposalHistoryProjector` cash test | Like posting-chart cash, but the first accepts `Cash (EUR) reserve` and the second also ignores the account type. | Retain; merging changes a displayed balance or which retained disposals are certified. |
| `PrivateCapitalUnitRegisterPreview.IsSettlementCash`, `BankJournalProposalPolicy` cash nodes | Cash in one named currency. | Retain; a narrower question. |
| `AmountReconciliationCheckContributor`, `InternalCashReconciliationCheckContributor` | Compare only the account named `Cash`, so a per-currency balance is not in the check. | Retain; needs a reviewed behaviour change. |
| `PostedLedgerAccountReconciliationSource`, `AnalysisExportServiceLedgerExtensions` | Match the exact name `Cash`, so per-currency cash is not in the figure. | Retain; the first compares with a broker balance in the book currency, so widening it changes a reconciliation result. |
| `ReportGenerationService.CalculateNetAssets` | Net assets summed from a trial balance, without statements. | Retain; no statements exist at that point. |
| `AggregatePortfolioService` and `WorkstationEndpoints.PortfolioAggregation` average cost (2026-12-22 candidate) | Not equivalent to the last digit. The service adds each position's own profit and cost; the endpoint adds per-fund shares that were divided first. | Retain. A shared function would change displayed totals. |
| `IAggregatePortfolioService.GetCrossStrategyExposure`, `GetNetPositionForSymbol` | Test callers only, and the first multiplies by a netted average cost that can be negative. Deprecated 2026-12-04. | Retain. The window in `contract-compatibility-matrix.md` is two minor releases or 60 days, whichever is longer, so not before 2027-02-02. |

Candidates found, not acted on:

| Area | Finding |
| --- | --- |
| End of a UTC day, `new DateTimeOffset(date.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero)` | About 60 sites, eight of them private `EndOfDay` helpers. |
| `MapSecurityValidationSeverity` | Identical in `ReconciliationRunService` and `ProviderLedgerReconciliationService`. |
| `IsUnresolvedStatus` | Identical in `ReconciliationRunService` and `ReconciliationRunContinuity`. |
| `StoredSymbolsAsync` | Identical in the Strategy Builder discovery and scan services. Open pull requests change that folder. |

## Removal Rules

- Remove only private members or unreachable branches after checking references, `nameof`, string
  literals, DI registration, reflection attributes, source generation, XAML bindings, and tests.
- Do not remove public contracts, persisted enum aliases, provider discovery attributes, ADR
  attributes, JSON serialization contexts, or route aliases as cleanup.
- Treat generated files, interop files, and archive-migration stubs as owner-controlled surfaces.
- Split any candidate that changes a public symbol, route tag, enum value, or provider contract into
  a separate reviewed refactor.

## Next Safe Cleanup Batches

- Re-run this inventory before each cleanup batch and compare findings instead of relying on stale
  status snapshots.
- Use the nearest module README and `docs/source/data/source-modules.yml` before any source edit.
- Prefer one cleanup category per change: obsolete-member migration, WPF code-behind noise,
  commented-out code, log hygiene, or docs routing.
- Validate source removals with the narrowest module test or build command listed in the source
  registry.
