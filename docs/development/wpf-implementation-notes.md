# WPF Desktop Application — Implementation Notes

**Version**: 1.8.x | **Last updated**: 2026-07-27 | **Status**: Paused (`DEC-UI-LANE-004`) — maintained, no new surfaces until `W8-WPF-PARITY-001` resumes

**Maintenance check (2026-10-05):** build/platform instructions and test routing were corrected
against the project files. The architecture inventory below retains its original review date.

## Overview

Meridian's WPF desktop application (`src/Meridian.Wpf/`) is the maintained desktop client; new work on it is paused and the browser workstation leads. It exposes Meridian capability through a workspace-based shell with a command palette, seven canonical workspaces (Trading, Portfolio, Accounting, Reporting, Strategy, Data, Settings), and compatibility aliases for legacy Research, Data Operations, and Governance routes.

When the desktop lane resumes, its first priority is closing web-UI parity gaps for screens that shipped browser-first while WPF was deferred (v0.24→v0.25). The prioritized gap list and closure sequence live in [`wpf-web-ui-alignment-plan.md`](../engineering/plans/wpf-web-ui-alignment-plan.md). For historical Wave two-to-four acceptance lanes, use [`archive/docs/plans/desktop-ui-workflow-acceptance-matrix.md`](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/desktop-ui-workflow-acceptance-matrix.md). Any desktop change must consume shared contracts, services, read models, or workstation endpoints before WPF composes the presentation, so neither client forks product state.

## Architecture

### Stack

- **.NET 10.0 + WPF** — Windows application target `net10.0-windows10.0.19041.0`; non-Windows builds compile a `net10.0` stub
- **MVVM** — `BindableBase` (from `Meridian.Ui.Services.Services`) + `INotifyPropertyChanged`
- **DI** — `Microsoft.Extensions.Hosting`; singleton services resolved via `IServiceProvider`
- **Shared services** — `Meridian.Ui.Services` and `Meridian.Ui.Shared` for cross-surface logic

### Project references

| Project | Role |
| --- | --- |
| `Meridian.Wpf` | Views, code-behind, WPF-specific services |
| `Meridian.Wpf.Tests` | 106 unit tests for WPF-specific services and shell projections |
| `Meridian.Ui.Services` | Shared service layer (CommandPaletteService, WorkspaceService, NavigationServiceBase, etc.) |
| `Meridian.Ui.Tests` | 171 tests for shared UI services |
| `Meridian.Ui.Shared` | Endpoint helpers, DTO extensions, HTML template generator |
| `Meridian.Contracts` | Shared domain contracts, including `Workstation/StrategyRunReadModels.cs` |

---

## Shell Architecture

### MainPage — workspace selector + grouped shell navigation + command palette

```text
Left Sidebar (288 px)
├── Header: logo, app title, version badge
├── RESEARCH section  (7 items)
├── TRADING section   (5 items)
├── DATA OPS section  (6 items)
├── GOVERNANCE section(6 items)
└── Footer: Ctrl+K command palette button, Help button

Top Header Bar (74 px)
├── Left: Back button, breadcrumb page title + description
└── Right: Connection status badge, Refresh, Notifications

Shell Summary Rail
├── Workflow summary strip
└── Shared context strip with page title, subtitle, badges, and attention rail

Content Frame
├── Single app-level fixture/offline indicator plus shell status badge
└── WPF Frame → page navigation
```

**Workspace-aware navigation** — `ShellNavigationCatalog.InferWorkspaceIdForPageTag()` maps a page tag to its home workspace so that clicking a sidebar item or executing a command palette entry also activates the correct workspace session state. `WorkspacePrimaryNavList`, `WorkspaceSecondaryNavList`, `WorkspaceOverflowNavList`, and `RelatedWorkflowNavList` all dispatch through the same `NavigateToPageCommand` contract when the operator changes selection.

**Desktop shell MVVM seam** — shell-owned route and pane orchestration now lives under `src/Meridian.Wpf/Shell/`. `IShellRouteRegistry` projects `ShellNavigationCatalog` into route metadata, `IPageContentFactory` preserves existing `NavigationService.CreatePageContent()` behavior for docked pages, `IShellNavigationCoordinator` bridges explicit route/pane state back to the retained frame navigation service, and `PaneHostViewModel` owns pane layout, active-pane, and dropped-page assignments. `MainPage` remains the compatibility shell while its split-pane code-behind is limited to frame/content wiring.
`Shell/Root` owns launch/deep-link and drop routing, `Shell/Session` owns workspace/window restore and persistence, `Shell/Refresh` owns cancellable shell context refresh scheduling, and `Shell/ViewModels` owns command-palette, operator-inbox, and workflow-summary presentation state. `MainWindow` should compose these services and forward WPF lifecycle events; it should not own JSON persistence, workspace-session decisions, file-drop routing, or launch-argument workflow logic directly.

**Canonical sidebar buckets** — the shell now standardizes the left-rail group labels as `Home`, `Active Work`, `Review / Alerts`, and `Admin / Support`. The workspace selector tiles expose the same grouping model in their hover help so operators can see the shell structure before they switch workspaces.

**Welcome landing next-action panel** — `WelcomePage` now turns the system-overview snapshot into three readiness checks (provider session, symbol inventory, storage target), a readiness progress strip, and a primary next-step recommendation. Provider, symbol, storage, and freshness blockers route the operator back into Data before the landing page suggests Strategy, Trading, or Accounting shells.

**Add Provider catalog filtering** — `AddProviderWizardPage` now keeps provider catalog filtering, active-filter state, result-scope copy, empty-state recovery, connection feedback, save feedback, credential guidance, and setup-progress fills bound to `AddProviderWizardViewModel`. The page still owns navigation and dynamic credential-field control creation, but it no longer mutates provider card item sources or filter button styles directly.

**Shared context-strip attention rail** — `WorkspaceShellContextStripControl` now promotes the highest-priority `Warning` or `Danger` badge into a dedicated attention rail after the page title and wrapped badge row. The rail collapses when the shell context is healthy and prioritizes `Critical` / `Attention`, then `Environment`, `Freshness`, and `Alerts` so trust-state regressions do not get buried inside dense shell chrome.

**Main shell context strip** — `MainPage` renders the shared context strip for workflow pages and suppresses it on workspace landing pages where the compact next-action row already carries the first operator handoff. The shell publishes an immediate fallback context before the async `WorkspaceShellContextService` refresh completes, so page title/subtitle and warning badges stay visible even when the richer context composition is delayed or unavailable. `WorkstationOperatingContextService.LoadAsync()` reserves its in-flight load task before raising catalog refresh events, which keeps shell-context subscribers from recursively starting another initial load while the catalog is being built.

**Operator queue action** — `MainPage` now consumes `GET /api/workstation/operator/inbox` through `IWorkstationOperatorInboxApiClient`, includes the selected account operating context as `fundAccountId` when one is active, colors the shell queue action from the inbox tone, and routes the first actionable work item by route metadata before falling back to its target page tag. Known shared routes open concrete workbenches such as `FundReconciliation`, `SecurityMaster`, or `AccountPortfolio` for brokerage-sync blockers instead of stopping on a workspace landing page. Queue attention text includes review count, severity, owner/source, and the concrete target page so the context-strip warning is actionable. The Trading shell uses the same account context when it requests shared operator readiness, so brokerage-sync blockers and account-scoped readiness stay aligned between the queue and the cockpit. Its desk briefing hero also resolves readiness work-item routes to concrete workbenches before broad shell tags when a warning or critical item blocks a ready active-run state. If the backend queue is unavailable, the action falls back to `NotificationCenter` instead of inventing shell-local readiness state.
The shell applies the shared inbox payload as soon as the endpoint returns, before slower workflow-summary refresh work completes, so blocked or warning queue state is not hidden behind unrelated summary latency.

**Page header visibility refinement** — `MainPage` now keeps the current page title visible in the primary shell header instead of leaving the bound title/subtitle collapsed. Standard density shows both title and subtitle, while compact density keeps the title visible and collapses the subtitle so the context switcher and next-action strip stay above the fold.

**Persistent status bar pipeline pressure** — `StatusBarControl` now shows a compact queue-pressure label beside throughput. `StatusBarViewModel` formats queue size/capacity or normalized utilization from the existing `StatusResponse.Pipeline` snapshot, colors the label by utilization thresholds, and includes the same queue state in the status tooltip without adding another timer, service call, or buffer.

**Strategy desk briefing hero** — `StrategyWorkspaceShellPage` now keeps the current strategy cycle, blocker, and next handoff visible above the market briefing. The hero reuses existing workflow-summary and active-run state so empty queues route into `Backtest`, queued promotion candidates route into `StrategyRuns`, and promotable active runs expose trading-review plus direct promotion actions without introducing a separate fetch path.

**Strategy run browser filter recovery** — `StrategyRunsPage` now shows visible-vs-recorded run scope beside search and overlays a dynamic empty state when no rows are visible. `StrategyRunBrowserViewModel` distinguishes a truly empty run library from search or mode filters that hide retained rows, and its `ClearRunFiltersCommand` restores the in-memory run list without another run-store read.

**RunMat output readiness** — `RunMatPage` now keeps the script output panel actionable before and during runs. `RunMatViewModel` projects output-line count, idle/streaming/empty-output guidance, and `StopRunCommand` availability from the existing in-memory output collection and run state, so the output list gains recovery context without adding another timer, process read, or persistence write.

**Batch Backtest result readiness** — `BatchBacktestPage` now replaces the blank results grid with a bound empty-state panel when no sweep rows are available. `BatchBacktestViewModel` projects idle, validation-blocked, running-before-first-result, failed-without-results, cancelled, and populated result states from the existing batch status counters and summaries without adding service calls, timers, or persistence writes.

**QuantScript run-history handoff** — `QuantScriptPage` now renders the execution-history state already maintained by `QuantScriptViewModel` as a dedicated `Run History` tab. The tab shows recorded executions, selected-run evidence, console preview, and existing Strategy Runs handoff commands without adding a new history read, timer, or execution-path side effect.

**Run Cash Flow empty-state guidance** — `RunCashFlowPage` now hides blank ladder and event grids when no retained cash-flow rows are available. `CashFlowViewModel` projects selected-run, missing-run, no-event, and loaded states from the already-loaded run cash-flow summary so the drill-in gives operators clear next steps without adding another run-store read.

**Run Cash Flow shared continuity posture** — `RunCashFlowPage` now shows a bound continuity posture strip for the selected retained run. `CashFlowViewModel` consumes the registered `StrategyRunContinuityService` when available and projects the shared portfolio, ledger, cash-flow, reconciliation, and warning state beside the cash-flow ladder, so W3 blocker paths such as missing portfolio or reconciliation evidence are visible without WPF inventing a desktop-only readiness rule. Use the focused `CashFlowViewModelTests` filter when changing this surface.

**Run Cash Flow blocked-continuity guard** — `CashFlowViewModelTests` now includes a retained-run scenario where cash-flow entries load successfully while shared continuity reports an open reconciliation blocker. The expected desktop presentation remains `Continuity blocked` with the shared `open-reconciliation-breaks` warning visible, which prevents the WPF cash-flow ladder from looking acceptance-ready just because rows are present.

**Accounting lane briefing card** — `AccountingWorkspaceShellPage` now keeps the selected accounting lane, blocker summary, and next handoff visible above the lane buttons. The hero state reuses the same fund-context, workflow-summary, reconciliation, reporting, and notification inputs already loaded for the shell, so lane switches update immediately without another service round-trip.

**Fund Accounts operator briefing** — `FundAccountsPage` now turns the static operator brief into a stateful fund-account handoff. `FundAccountsViewModel` projects fund-context, empty account queue, missing route evidence, blocked provider routes, shared-data access gaps, ready-for-reconciliation states, and balance-evidence snapshot posture from the already-loaded account queue, route previews, provider bindings, balance history, and `FundStructureSharedDataAccessDto` baseline without another service call.

**Account Portfolio position readiness** — `AccountPortfolioPage` now replaces the blank positions grid with view-model-owned guidance for no account context, first load, unavailable account snapshots, and accounts with no open positions. `AccountPortfolioViewModel` owns the empty-state copy, visibility, and refresh eligibility while reusing the existing account-detail endpoint and timer path.

**Aggregate Portfolio position readiness** — `AggregatePortfolioPage` now replaces the blank desk-level positions grid with view-model-owned guidance for first load, active refresh, unavailable aggregate endpoints, and loaded snapshots with no netted positions. `AggregatePortfolioViewModel` owns the empty-state copy and grid visibility while reusing the existing aggregate/exposure endpoints, refresh command, and polling timer.

**Portfolio Import action readiness** — `PortfolioImportPage` now binds file, index, and manual-entry actions to `PortfolioImportViewModel` commands instead of page click handlers. The view model owns import readiness copy, command enablement, and manual symbol counts so invalid file/manual actions are disabled before service calls start, while the view stays focused on layout and rendering.

**Advanced Analytics action readiness** — `AdvancedAnalyticsPage` now binds refresh, report generation, gap analysis, repair confirmation, provider comparison, and status dismissal to `AdvancedAnalyticsViewModel` commands. The view model owns comparison readiness copy and the inline repair-confirmation state from the already-loaded gap analysis result, so repair no longer depends on a page-level `MessageBox` and no new service calls, timers, or persistence writes are introduced.

**Analysis Export fail-closed availability** — `AnalysisExportPage` binds export launch and preset save actions to `AnalysisExportViewModel` commands instead of page click handlers, but neither command claims execution or persistence. The page's destination, metric, chart, summary, and preset options are not represented by the canonical analysis-export service, so actions stay disabled with explicit unavailable guidance and recent history stays empty until backend-confirmed rows are connected.

**Analysis Export Wizard fail-closed availability** — `AnalysisExportWizardPage` binds add-symbol, back, next, and cancel actions to `AnalysisExportWizardViewModel` commands instead of page click handlers. The view model still supports configuration review, but the terminal action is disabled and the review explicitly says destination access, data availability, output size, and export submission were not tested or performed. No seeded symbols, fictional PASS checks, size estimates, queued-success claims, service calls, timers, or persistence writes remain.

**Export Presets readiness** — `ExportPresetsPage` now binds save/delete actions to `ExportPresetsViewModel` commands instead of page click handlers. The view model owns preset-library state, empty-state copy, save-readiness title/detail text, status visibility, and built-in preset delete gating so reporting operators see whether a preset can be saved or removed before acting, without adding service calls, timers, or persistence writes.

**Data Export** — `DataExportPage` exports recorded trades and quotes through the shared `AnalysisExportService` and lists only results the host returned. `DataExportViewModel` has no WPF dependency, so `tests/Meridian.Tests/Ui/DataExportViewModelTests.cs` covers it on every platform. The page offers no database, webhook or schedule control because no service backs them; Lean export opens `LeanIntegrationPage`.

**Data Sampling readiness** — `DataSamplingPage` now binds symbol add, sample generation, and preset save actions to `DataSamplingViewModel` commands instead of page click handlers. The view model owns sample readiness title/detail text, symbol-scope copy, validation state, command enablement, and retained recent-sample state, so invalid sample requests are explained before launch without adding service calls, timers, or persistence writes.

**Data Sources edit readiness** — `DataSourcesPage` now binds provider, data type, feed, provider options, symbol scope, source-row actions, and save enablement through `DataSourcesViewModel`. The view model owns edit-readiness title/detail copy, field validation visibility, source scope text, and command gating so invalid source setup is explained before save and provider options persist without page event relays.

**Time Series Alignment action readiness** — `TimeSeriesAlignmentPage` now binds alignment setup, symbol chips, preset application, validation, run progress, results, and recent alignment history through `TimeSeriesAlignmentViewModel`. The view model owns command enablement and inline readiness copy for missing symbols, dates, or selected fields, then maps the bound setup into the existing `TimeSeriesAlignmentService` request without adding backend behavior, polling, or persistence writes.

**Symbols filter recovery** — `SymbolsPage` now binds search text, subscription scope, exchange scope, visible-row copy, filter-aware empty-state copy, and the `Clear Filters` action through `SymbolsPageViewModel`. Bulk action buttons bind to the view-model-owned selection state, so filtered-out lists and selected rows recover without another backend read or page-owned filter logic.

**Symbol Mapping MVVM workflow** — `SymbolMappingPage` now binds provider catalogs, provider options, test results, add-mapping readiness, mapping counts, empty-state visibility, and remove-confirmation state through `SymbolMappingViewModel`. Import/export still owns the native file dialogs in the view, but CSV content, mapping mutations, validation copy, and command gating flow through the view model without adding service calls, timers, or persistence behavior.

**Collection Sessions lifecycle readiness** — `CollectionSessionPage` now binds create, refresh, pause, and stop actions through `CollectionSessionViewModel` commands. The view model owns the lifecycle readiness card, busy/loading visibility, active-session action gating, empty-history recovery, and service/notification seams, so capture-session workflow state is testable while the page code-behind stays limited to first-load initialization.

**Fund Ledger reconciliation filter recovery** — the reconciliation workbench inside `FundLedgerPage` now exposes a bound `Reset Filters` action beside queue refresh. `FundLedgerViewModel` tracks active break-queue, scope, and local-search filters, restores the already-loaded open queue without another service read, and updates the empty-state copy when filters hide retained break rows.

**Fund Ledger reconciliation calibration posture** — `FundReconciliationWorkbenchService` now loads `GET /api/workstation/reconciliation/calibration-summary` through `IWorkstationReconciliationApiClient` while it loads the break queue. `FundLedgerViewModel` projects the returned status, pending sign-off count, missing metadata count, and tolerance-profile rollups into `FundLedgerPage` so governance operators can see calibration blockers before resolving or signing off reconciliation work. Use the focused `FundLedgerViewModelTests` and `FundReconciliationWorkbenchServiceTests` filters when changing this surface.

**Fund Ledger reconciliation lifecycle and sign-off posture** — `FundLedgerViewModel` now projects selected break lifecycle copy and required sign-off posture from the already-loaded shared reconciliation queue row. `FundLedgerPage` binds that state inside the reconciliation detail panel so operators can trace detection -> review -> decision -> audit posture and required governance role without WPF inventing a separate case-status rule. Use the focused `FundLedgerViewModelTests` and `FundReconciliationWorkbenchServiceTests` filters when changing this surface.

**Fund Ledger reconciliation decision recovery** — resolving or dismissing a selected break refreshes the queue from the shared workstation reconciliation endpoint and keeps the closed break selected under the `All` filter. The detail panel now calls out that a captured decision still blocks close approval while required sign-off remains pending, and the audit tab retains the decision note returned from the shared queue path.

**Trading desk briefing hero** — `TradingWorkspaceShellViewModel` now owns the Trading shell presentation state, with `TradingWorkspaceShellPresentationService` composing active-run, workflow-summary, fund/account context, capital, and shared operator-readiness inputs into bound UI state. `TradingWorkspaceShellPage` is limited to WPF lifecycle, tone resources, dock hosting, and navigation forwarding. The hero and validation card still cover context-required, replay-mismatch, controls-blocked, paper-review, live-oversight, DK1 sign-off, and account-scoped brokerage-sync states without adding backend behavior or changing route tags.

**Trading Hours session briefing** — `TradingHoursPage` now turns the current market calendar state into a compact desk handoff beside the exchange status card. `TradingHoursViewModel` projects live-risk, pre-market staging, after-hours review, and closed-planning copy from the existing calendar status response or local fallback calculation, and the holiday card shows explicit missing-calendar or unavailable-calendar guidance instead of a blank table, without adding a service call, timer, or persistence write.

**Live view polling** — `OrderBookViewModel` and `LiveDataViewerViewModel` poll through `SingleFlightRefresh` (`Meridian.Ui.Services`). A timer tick is skipped while a refresh is in flight; only a symbol change, deactivation, or the 10-second limit cancels one, so a server slower than the tick still delivers.

**Order Book order-flow posture** — `OrderBookPage` now places a compact posture strip between the page hero and depth ladder. `OrderBookViewModel` owns the selected symbol, selected depth level, depth-level options, and posture projection so the header selectors bind directly to VM state while the already-loaded ladder and recent-trade window continue to drive spread, cumulative-delta, tape-readiness, and bid/ask pressure copy without adding another polling path or changing the allocation-sensitive heatmap render loop.

**Position Blotter empty-state reset** — `PositionBlotterPage` now replaces a blank grid with a focused empty-state card when no rows are displayed. Filter/search misses explain that hidden rows can be restored with `Reset Filters`, while truly empty snapshots keep reset disabled and leave `Refresh` as the recovery action.

**Position Blotter in-place refresh** — the 5-second refresh no longer rebuilds the grid. Rows are matched by a stable key, only changed values notify, and selection, collapsed groups, focus, and scroll position are kept. The rows are one virtualized list of group headers and positions, so the page creates visuals only for what is on screen. The refresh stops while the page is hidden or its docked tab is not selected, and returning reads again at once. A failed read keeps the last rows under a stale-data notice and disables close and upsize until a read succeeds; a 401 or 403 clears the rows. A row hidden by a filter is deselected. The matching logic is in `Meridian.Ui.Services` (`KeyedCollectionSync`, `PositionBlotterRowKeys`) and is tested in `Meridian.Ui.Tests`, which also runs on Linux.

**Provider Health posture briefing** — `ProviderHealthPage` now places a compact briefing card ahead of the streaming and backfill provider grids. `ProviderHealthViewModel` projects stale snapshots, offline streaming sessions, mixed provider states, blocked backfill coverage, and ready posture from already-loaded provider counts so the page exposes one next handoff, a target surface, and automation IDs without adding another polling path.

**System Health triage briefing** — `SystemHealthPage` now places a compact system triage card between the hero and resource metrics. `SystemHealthViewModel` projects provider posture, storage pressure, corrupted/orphaned storage evidence, and retained event severity into one next handoff with provider, storage, and event chips, reusing the page's existing health snapshots without adding a backend call. Provider and recent-event empty states now distinguish a pending first scan from a completed empty snapshot, so support operators do not read "no providers" or "no events" as confirmed before the page has loaded that section.

**Notification Center history recovery** — `NotificationCenterPage` now exposes a `Reset Filters` action when search, unread-only, or severity filters hide retained notification history. `NotificationCenterViewModel` resets the history filters against the already-loaded notification window, owns the `All` severity toggle, and keeps the severity checkboxes two-way bound so the visible filter controls match the recovered history scope without a new service read or code-behind synchronization.

**Activity Log triage strip** — `ActivityLogPage` now keeps retained error count, warning count, visible entry count, latest entry time, and active filter scope above the virtualized list. `ActivityLogViewModel` projects this from the retained in-memory log window and owns the level, category, and search filter bindings; when filters hide retained entries, the empty state exposes a bound `Reset Filters` action that restores the in-memory activity window without another backend request or code-behind synchronization. The header actions now follow the same retained-window state: `Export` disables when no rows are visible, and `Clear` disables until there is retained activity to remove.

**Messaging Hub delivery posture** — `MessagingHubPage` now promotes message-flow state into a compact delivery posture panel with recent-activity scope text and an automation-addressable empty state. `MessagingHubViewModel` derives waiting, subscriber-ready, flowing, and failure-review copy from the page's existing session counters and subscription counts, keeps only the latest 50 activity rows, and exposes bound refresh and clear commands so the header shows the last statistics refresh while the Clear button disables itself when there is no retained activity to clear.

**Watchlist posture card** — `WatchlistPage` now summarizes saved watchlists, pinned lists, symbol coverage, current search scope, and the next operator action above the grid. `WatchlistViewModel` projects this from already-loaded local watchlist display models, so search misses and unpinned libraries get actionable copy without another service call; the search-miss empty state also exposes a bound `Clear Search` recovery action that resets the in-memory filter.

**Data Quality symbol search recovery** — `DataQualityPage` now distinguishes an empty monitored-symbol library from a symbol-filter search miss. The `Quality by Symbol` panel shows the active filter scope, search-miss copy, and a `Clear Filter` recovery action backed by `DataQualityViewModel` in-memory filtering, so operators can recover without refreshing or leaving the page.

**Data Browser stored files** — `DataBrowserPage` lists the market-data files stored on the host. `StoredFileCatalogClient` (`Meridian.Ui.Services`) reads them from `POST /api/workstation/data/query`, the route the browser's Data query page uses, so the same permission applies. The page never shows generated rows: a failed read empties the list and gives the reason, an uncounted file reads "Not counted", and a list cut at 10,000 files, or at a lower host row limit, says so. `DataBrowserViewModel` owns the filters, sort, paging, export and `Reset Filters` command over the loaded list. Saved filters are restored before the read starts, so a slow host does not overwrite what the operator types.

**Storage preview scope strip** — `StoragePage` now annotates the live file-structure preview with a bound scope strip that shows the selected root, naming convention, and compression mode. `StorageViewModel.RefreshPreview()` normalizes relative Windows and POSIX-style preview roots, updates the sample tree, and exposes automation IDs for the preview scope, guidance, tree, estimate, and selector controls without adding another storage scan or persistence write.

**Storage archive posture** — `StoragePage` now places an archive-posture card above the configuration and preview panels. `StorageViewModel` projects daily growth, capacity horizon, last scan, and one operator handoff from the already-loaded `StorageAnalytics` snapshot, so capacity pressure and stalled archive growth are visible without adding another storage scan, timer, or persistence write.

**Data next-handoff card** — `DataWorkspaceShellPage` turns the previously static right-side hero card into a priority handoff surface. Provider outages, storage blockers, resumable backfills, active exports, collection sessions, and steady-state readiness each project one explicit CTA with a target label, while the same hero shows compact provider, backfill, and storage health chips so operators can confirm the readiness posture before scanning the full workbench.

**Backfill start readiness** — `BackfillPage` now shows an automation-addressable start-readiness card above the run controls. `BackfillViewModel` owns symbol normalization, date-range validation, request scope text, validation label visibility, and Start enablement so empty-symbol and invalid-date states are visible before an operator launches a historical backfill; the page code-behind only refreshes the VM from existing WPF controls and delegates the launch to the existing backfill command path.

**Schedule Manager MVVM state** — `ScheduleManagerPage` now binds backfill, maintenance, template refresh, empty/error copy, and cron validation through `ScheduleManagerViewModel`. The page code-behind only wires construction and first-load initialization, while the view model owns command enablement and UTC next-run presentation without adding backend calls, timers, or persistence writes.

**Admin Maintenance cleanup readiness** — `AdminMaintenancePage` now renders a cleanup readiness card with preview, execution, and confirmation actions bound through `AdminMaintenanceViewModel`. The view model owns preview scope, empty/error copy, destructive-action gating, inline confirmation state, and cleanup execution reset behavior while the page keeps cleanup rendering and layout concerns in XAML.

**Admin Maintenance schedule readiness** — `AdminMaintenancePage` now renders a schedule readiness strip and binds Save Schedule through `AdminMaintenanceViewModel`. The view model owns selected-operation summary, frequency copy, validation, and save command enablement so an enabled schedule cannot be saved without at least one maintenance operation.

**Retention Assurance cleanup readiness** — `RetentionAssurancePage` now renders a cleanup readiness card and inline confirmation panel bound through `RetentionAssuranceViewModel`. The view model owns guardrail inputs, retention-policy parsing, validation result rows, dry-run result copy, destructive-action gating, busy/error status, and cleanup reset behavior, while the page keeps legal-hold and audit-list rendering in WPF. No new polling, timers, or persistence behavior is added beyond the existing retention service calls.

**Security Master runtime fallback** — `SecurityMasterViewModel.SearchAsync()` now checks `ISecurityMasterRuntimeStatus.IsAvailable` before issuing workstation search calls so an unconfigured desktop shows the runtime guidance text instead of a misleading zero-results message.

**Security Master search recovery** — `SecurityMasterPage` now exposes a bound `SearchCommand` for the search button and `Enter` key plus a bound `Clear Search` action in the search strip and in the results empty-state card. `SecurityMasterViewModel` tracks attempted searches, unavailable-runtime recovery, result count, query scope, and search-command availability locally so operators can run or reset a search without code-behind workflow logic.

**Security Master conflict operator lane** — the workstation conflict queue now groups open mismatches by security, scores severity and auto-resolve confidence from the selected field mismatch, and turns fund-review, reconciliation, cash-flow, and report-pack jumps on only when the active conflict actually affects those downstream workflows.

**Security Master trust posture** — detail refresh now loads economic-definition provenance, latest history actor/timestamp, and trading-parameter coverage so the selected security surface can answer whether the instrument definition is ready for downstream portfolio, ledger, reconciliation, and reporting use.

**Security Master trust workbench** — the selected-security workspace is now organized as `Overview`, `Identity & Provenance`, `History`, `Conflict Queue`, and `Corporate Actions`. The overview surface adds trust summary, downstream impact, and recommended-action cards; the conflict queue adds selected-security filters plus low-risk bulk assist; the right rail now exposes `Trust Posture`, `Selected Security`, and `Next Best Actions`.

**Security Master trust workflow client** — `SecurityMasterViewModel` now consumes `SecurityMasterTrustSnapshotDto` and bulk conflict-resolution results through the typed workstation API client, keeps dispatcher hops explicit as `System.Windows.Application`, routes downstream fund-operations jumps with the active fund profile attached, and leaves global ingest polling independent from the selected-security trust snapshot refresh path.

**Selection suppression** — `_suppressNavSelection` prevents feedback loops when the NavigationService drives sidebar selection changes programmatically.

### Workspace system (`WorkspaceService`, `WorkspacePage`)

Seven built-in workspace templates:

| Workspace ID | Pages |
| --- | --- |
| `trading` | TradingShell, OrderBook, PositionBlotter, RunRisk |
| `portfolio` | PortfolioShell, RunPortfolio, FundAccounts |
| `accounting` | AccountingShell, RunLedger, FundLedger |
| `reporting` | ReportingShell, ReportPacks, EvidenceWorkbench |
| `strategy` | StrategyShell, Backtest, RunMat, StrategyRuns, Charts |
| `data` | DataShell, Provider, ProviderHealth, Symbols, Backfill, Storage, DataExport |
| `settings` | SettingsShell, Settings, Diagnostics, AdminMaintenance |

Persisted legacy IDs such as `research`, `data-operations`, and `governance` are normalized to the
canonical Strategy, Data, and Accounting workspaces during restore.

Each workspace persists:

- `ActivePageTag` — last active page within the workspace
- `OpenPages` — MRU list (max 8)
- `WidgetLayout`, `ActiveFilters`, `WorkspaceContext` — per-workspace state
- `WindowBounds` — restored on session resume

### Command Palette (`CommandPaletteService`, `Ctrl+K`)

- **~55 navigation commands** — one per registered page, each labelled with its workspace context
- **8 action commands** — Start/Stop collector, Run backfill, Refresh, Add symbol, Toggle theme, Save, Search
- **Fuzzy search** — exact → prefix → contains → character-sequence fuzzy, top-15 results
- **Recency tracking** — LRU 10, shown when palette opens empty
- **In-input result traversal** — when the shell palette is open, `Up` and `Down` move the selected result without leaving the search box; `Enter` opens the selection and `Esc` closes the overlay
- **Workspace labels** in descriptions: `Strategy workspace — Dashboard`, `Trading workspace — LiveData`, etc.

---

## Page Registry

Catalog-backed desktop pages now live in the `ShellNavigationCatalog` partials under
`src/Meridian.Wpf/Models/`. `NavigationService.RegisterAllPages()` and the WPF DI setup both loop
over that catalog, so adding a new shell page typically requires:

1. the page and its view model
2. one `ShellNavigationCatalog` entry
3. optionally, a workspace default-pane entry if the page should open in a shell layout

Only non-catalog utility pages still need direct manual registration in `App.xaml.cs`.

### Strategy workspace pages

| Tag | Class | Notes |
| --- | --- | --- |
| `Dashboard` | `DashboardPage` | Default landing page |
| `Watchlist` | `WatchlistPage` | |
| `RunMat` | `RunMatPage` | Quant / script lab |
| `Charts` | `ChartingPage` | Candlestick / time-series |
| `OrderBook` | `OrderBookPage` | Live L2 depth |
| `StrategyRuns` | `StrategyRunsPage` | Strategy run browser |
| `RunDetail` | `RunDetailPage` | Run execution summary drill-in |
| `AdvancedAnalytics` | `AdvancedAnalyticsPage` | |

### Trading workspace pages

| Tag | Class | Notes |
| --- | --- | --- |
| `Backtest` | `BacktestPage` | |
| `LiveData` | `LiveDataViewerPage` | Real-time feed viewer |
| `RunPortfolio` | `RunPortfolioPage` | Positions, exposure, P&L drill-in |
| `LeanIntegration` | `LeanIntegrationPage` | QuantConnect Lean engine |
| `PortfolioImport` | `PortfolioImportPage` | CSV/bulk import |
| `TradingHours` | `TradingHoursPage` | Market calendar |

### Data workspace pages

| Tag | Class |
| --- | --- |
| `Provider` | `ProviderPage` |
| `ProviderHealth` | `ProviderHealthPage` |
| `DataSources` | `DataSourcesPage` |
| `Symbols` | `SymbolsPage` |
| `SymbolMapping` | `SymbolMappingPage` |
| `SymbolStorage` | `SymbolStoragePage` |
| `IndexSubscription` | `IndexSubscriptionPage` |
| `Options` | `OptionsPage` |
| `Backfill` | `BackfillPage` |
| `Storage` | `StoragePage` |
| `DataBrowser` | `DataBrowserPage` |
| `DataCalendar` | `DataCalendarPage` |
| `DataExport` | `DataExportPage` |
| `DataSampling` | `DataSamplingPage` |
| `TimeSeriesAlignment` | `TimeSeriesAlignmentPage` |
| `AnalysisExport` | `AnalysisExportPage` |
| `AnalysisExportWizard` | `AnalysisExportWizardPage` |
| `ExportPresets` | `ExportPresetsPage` |
| `EventReplay` | `EventReplayPage` |
| `PackageManager` | `PackageManagerPage` |
| `Schedules` | `ScheduleManagerPage` |

### Accounting workspace pages

| Tag | Class |
| --- | --- |
| `DataQuality` | `DataQualityPage` |
| `CollectionSessions` | `CollectionSessionPage` |
| `ArchiveHealth` | `ArchiveHealthPage` |
| `ServiceManager` | `ServiceManagerPage` |
| `SystemHealth` | `SystemHealthPage` |
| `Diagnostics` | `DiagnosticsPage` |
| `StorageOptimization` | `StorageOptimizationPage` |
| `RetentionAssurance` | `RetentionAssurancePage` |
| `AdminMaintenance` | `AdminMaintenancePage` |
| `RunLedger` | `RunLedgerPage` |
| `ActivityLog` | `ActivityLogPage` |
| `MessagingHub` | `MessagingHubPage` |
| `NotificationCenter` | `NotificationCenterPage` |

### Support / cross-workspace pages

| Tag | Class |
| --- | --- |
| `Help` | `HelpPage` |
| `Welcome` | `WelcomePage` |
| `Settings` | `SettingsPage` |
| `KeyboardShortcuts` | `KeyboardShortcutsPage` |
| `SetupWizard` | `SetupWizardPage` |
| `AddProviderWizard` | `AddProviderWizardPage` |
| `Workspaces` | `WorkspacePage` |

---

## Shared Workstation Contracts

All workstation-facing read models live in `src/Meridian.Contracts/Workstation/`.

### `StrategyRunReadModels.cs`

```text
StrategyRunMode           — Backtest | Paper | Live
StrategyRunEngine         — MeridianNative | Lean | BrokerPaper | BrokerLive
StrategyRunStatus         — Pending | Running | Paused | Completed | Failed | Cancelled | Stopped
StrategyRunPromotionState — None → CandidateForPaper → CandidateForLive → LiveManaged

StrategyRunSummary        — summary row for browser / recent-run list
StrategyRunDetail         — expanded detail; embeds Portfolio + Ledger summaries
StrategyRunExecutionSummary — fills, commissions, margin, audit flags
StrategyRunPromotionSummary — promotion state + reasoning
StrategyRunGovernanceSummary — parameter/portfolio/ledger/audit coverage flags
StrategyRunComparison     — side-by-side multi-run comparison row (Sharpe, drawdown, XIRR)

PortfolioSummary          — equity, cash, gross/net exposure, realized/unrealized P&L, positions
PortfolioPositionSummary  — per-symbol: quantity, cost-basis, P&L, security ref
LedgerSummary             — asset/liability/equity/revenue/expense balances, trial-balance, journal
LedgerTrialBalanceLine    — account row with symbol and security resolution
LedgerJournalLine         — journal entry row (debits, credits, description)
WorkstationSecurityReference — lightweight Security Master ref used by portfolio + ledger surfaces
```

### `ReconciliationDtos.cs`

```text
ReconciliationRunRequest  — RunId, tolerance thresholds
ReconciliationBreakDto    — check ID, category, status, variance, source metadata
ReconciliationBreakCategory — AmountMismatch | MissingLedgerCoverage | MissingPortfolioCoverage | ...
```

### `SecurityMasterTrustWorkbenchDtos.cs`

```text
SecurityMasterTrustSnapshotDto            — selected-security workbench snapshot
SecurityMasterEconomicDefinitionDrillInDto — typed winning-source provenance fields
SecurityMasterTrustPostureDto            — trust tone, summary, conflict/trading-parameter posture
SecurityMasterSourceCandidateDto         — winning source plus challenger candidates
SecurityMasterConflictAssessmentDto      — preserve-winner / challenger / dismiss-equivalent recommendations
SecurityMasterDownstreamImpactDto        — workflow-summary portfolio / ledger / reconciliation / report-pack impact
SecurityMasterRecommendedActionDto       — ordered next-best operator actions
BulkResolveSecurityMasterConflictsRequest / Result — low-risk bulk-assist contract
```

Shared workstation routes now include:

- `GET /api/workstation/security-master/securities/{securityId}/trust-snapshot?fundProfileId={optional}`
- `POST /api/workstation/security-master/conflicts/bulk-resolve`

---

## Strategy Run Workstation — ViewModel Layer

| ViewModel | Key properties | Commands |
| --- | --- | --- |
| `StrategyRunBrowserViewModel` | `Runs`, `SearchText`, `SelectedModeFilter`, `RunScopeText`, `EmptyStateTitle`, `EmptyStateDetail`, `CanChooseComparisonRun`, `ComparisonGuidanceText` | `RefreshCommand`, `OpenDetailCommand`, `OpenPortfolioCommand`, `OpenLedgerCommand`, `CompareRunsCommand`, `ClearComparisonCommand`, `ClearRunFiltersCommand` |
| `StrategyRunDetailViewModel` | Execution summary, mode, timing, P&L, parameters | Cross-nav to Browser / Portfolio / Ledger |
| `StrategyRunPortfolioViewModel` | `TotalEquity`, `Cash`, exposure, `Positions` | Security Master resolve count |
| `StrategyRunLedgerViewModel` | `TrialBalance`, `Journal`, account balances | Security resolve count |

Parameter passing follows the standard MVVM drill-in pattern: `NavigationService.NavigateTo(tag, runId)` → `page.DataContext.Parameter = runId` → `LoadFromParameterAsync()`.

`StrategyRunsPage` keeps the comparison picker visible but now gates it from the already-loaded run list and explains the next step when there is no primary run, only one visible run, the same run is selected twice, or a distinct comparison is ready.

---

## Services Layer

### WPF-specific services (`Meridian.Wpf.Services`)

| Service | Responsibility |
| --- | --- |
| `NavigationService` | Frame-based navigation; 50+ pages; history, breadcrumb, onboarding tour hooks |
| `ConnectionService` | Provider connection state; latency tracking |
| `ConfigService` | App configuration with `ConfigPath` |
| `ThemeService` | Dark/Light; persisted; Windows accent integration |
| `NotificationService` | Toast notifications and alert routing |
| `LoggingService` | Structured log sink |
| `KeyboardShortcutService` | 20+ global shortcuts |
| `MessagingService` | Inter-component messaging bus |
| `FirstRunService` | Setup wizard gating |
| `WorkspaceService` | Workspace + session state persistence (re-export of shared base) |

### Shared services (from `Meridian.Ui.Services`)

`CommandPaletteService`, `NavigationServiceBase`, `WorkspaceService` base, `SearchService`, `FixtureModeDetector`, `OnboardingTourService`, `ActivityFeedService`, `AlertService`, `DataQualityPresentationService`, and 40+ additional services used by both the WPF app and the web dashboard.

---

## Keyboard Shortcuts

| Shortcut | Action |
| --- | --- |
| `Ctrl+K` | Open command palette |
| `Ctrl+D` | Dashboard |
| `Ctrl+B` | Backfill |
| `Ctrl+W` | Watchlist |
| `Ctrl+Y` | Symbols |
| `Ctrl+Q` | Data Quality |
| `Ctrl+0` | Settings |
| `Ctrl+Shift+B` | Backtest |
| `Ctrl+Shift+S` | Start collector |
| `Ctrl+Shift+Q` | Stop collector |
| `Ctrl+Shift+T` | Toggle theme |
| `Ctrl+R` | Run backfill |
| `Ctrl+N` | Add symbol |
| `Ctrl+F` | Search symbols |
| `Ctrl+S` | Save |
| `F1` | Help |
| `F5` | Refresh (same shell refresh as the toolbar Refresh button) |

### Saved shortcut overrides

Changes made through `KeyboardShortcutService.UpdateShortcut` or `SetShortcutEnabled` are saved
with the other desktop shell preferences
(`%LOCALAPPDATA%\Meridian\desktop-shell-preferences.json`, via
`SettingsConfigurationService.SetShortcutOverrides`) and reapplied at startup, where `App.xaml.cs`
attaches the store. Only differences from the defaults are stored. At load, an override is skipped
when its action is not a default shortcut, its key or modifiers do not parse, it collides with
another shortcut, or it would leave Start/Stop Collector, Toggle Connection, or Delete Selected
without Ctrl or Alt. Collisions are checked against the whole saved set, so a saved swap of two
chords reapplies both; when two saved rebindings claim one chord the earlier entry keeps it.
That local file is a cache: the overrides also follow the operator through the host preferences
(see below).

`KeyboardShortcutsPage` is the in-app editor, backed by `KeyboardShortcutsViewModel`. Each row
offers **Rebind** (captures the next key chord; bare Ctrl/Shift/Alt/Win presses are ignored and
global shortcut handling is suspended until the capture ends or the page unloads), an **On**
toggle, and **Reset** (restores that shortcut's default chord and enabled state). A chord that
fails `KeyboardShortcutService.IsBindingAllowed` or collides per `HasConflict` is refused with an
inline reason naming the rule or the shortcut that holds the chord; `UpdateShortcut` is only
called for accepted chords. A per-row reset is refused while another shortcut has been rebound onto
that default chord. **Reset to defaults** clears every override.

### Theme and density follow the operator

The shell theme and density come from the operator's host preferences
(`/api/workstation/operator/preferences`), the same set the browser workstation syncs, through
`DesktopOperatorPreferenceSync` (`Meridian.Ui.Services`) and `WpfDesktopPreferenceSurface`. Values
the host holds are applied at startup; a desktop change saves only appearance and density and keeps
the browser's other values. The browser's `spacious` density shows as Standard here and is not
narrowed by a desktop save. With no reachable host (or in fixture mode) theme and density stay
local; the theme then starts as Light as before.

### Shortcut overrides follow the operator

Desktop shortcut overrides are saved with the operator's host preferences as `DesktopKeyBindings`,
separate from the browser's shortcut overrides because the two clients have different actions and
chord formats. At startup a host set replaces this desktop's, and an empty host set restores every
default. When the host has no desktop set yet, this desktop's local overrides are saved up, so the
first desktop to sync seeds the others. A rebind, toggle or reset in `KeyboardShortcutsPage` re-reads
the host set and saves only the desktop shortcut overrides. Host overrides that this desktop cannot
apply (an unknown action, an unparseable key, a colliding chord) are skipped, and the local
`desktop-shell-preferences.json` keeps what applied, so the overrides still load offline. A browser
save never clears them. Another desktop's change arrives at the next start; last write wins.

### Notifications and quiet hours follow the operator

The Settings page Notifications card edits the live `NotificationService` settings: **Show pop-up
notifications**, the five types (connection, errors, backfill, data gaps, storage) and quiet hours
typed as 24-hour `HH:mm` times. Each change applies at once and is saved with the operator's host
preferences, the same set the browser's Settings > Preferences > Notifications card edits, so either
client can change it. Quiet hours are read in the operator's display time zone; a window ending
earlier than it starts runs past midnight and its end minute is not quiet. The host set is applied at
startup; another client's change arrives at the next start. Without a reachable host the defaults
apply for the run. The pop-up switch is no longer read from the configuration file. **Send Test
Notification** reports when pop-ups are off or held by quiet hours instead of showing nothing. The
sound choice stays local and is not applied yet.

### Timestamps follow the display time zone

Timestamps that the desktop labels with a zone use `FormatHelpers.FormatDisplayTimestamp`
(`Meridian.Ui.Services`), or `DisplayTimestampConverter` from XAML, never a hand-written `" UTC"`
suffix. The zone is the operator's host display time zone, applied to `DisplayTimeZone` at startup
and whenever the desktop saves preferences; it is UTC when unset, when the host cannot be read, or
when this machine cannot resolve the zone. UTC labels are unchanged ("2026-07-05 12:00 UTC"); other
zones show local time with the offset for that instant ("2026-07-05 13:00 UTC+01:00"). Code that
parses a formatted label back uses `TryParseDisplayTimestamp`. Open screens reformat on their next
refresh. This is display only: stored, audit and ledger values stay UTC. A page that uses `DisplayTimestampConverter` declares it in its own resources, like the other
page converters, because pages also load without `App.xaml`.

### One refresh control

The shell toolbar Refresh button and `F5` are the single refresh control. `MainPageViewModel`
asks `PageRefreshResolver` (`Services/PageRefreshResolver.cs`) for the active page's reload command
and executes it in place, so selection, filters, and typed input survive and no Back entry is
added. `F5` also still sends the `RefreshStatus` message.

Resolution order (`Contracts/IPageRefreshTarget.cs` holds the contracts):

1. Chrome hosts that implement `IPageRefreshContentHost` (`WorkspaceDeepPageHostPage`) and hosting
   `Frame`s are unwrapped to the page they show.
2. `IPageRefreshTarget` on the page, then on its `DataContext`. `DashboardViewModel`,
   `ProviderHealthViewModel`, `DataQualityViewModel`, and every workspace shell page implement it.
3. A public `RefreshCommand` property on the `DataContext`, then on the page (convention).
4. A view model marked `IPageRefreshOptOut` is never matched by convention. Use it when
   `RefreshCommand` does more than re-read; `PluginManagementViewModel` opts out because its
   command re-runs plugin loading.

A page with no reload command is re-navigated, which rebuilds it and adds a Back entry. A command
that is found but cannot execute (a load is already running) is left alone.

The refresh fans out without navigating:

- **Workspace shell pages.** `WorkspaceShellPageBase.RefreshCommand` runs the shell page's own
  reload path (`RefreshShellInPlaceAsync`, overridden by each of the seven shells) and then
  `PageRefreshResolver.RefreshAllInPlace` over `MeridianDockingManager.GetOpenPageContents()`, so
  docked and floating panes reload in place and keep their state.
- **Split panes.** `MainPage` supplies the content of every visible pane other than the active one;
  those reload in place when they expose a command. Only the active pane falls back to
  re-navigation.

Pages do not carry their own page-level Refresh button or action. A page may show a local `Retry`
bound to the same command inside an error state, keep an empty-state action, and keep buttons that
reload one sub-panel through a different command.

---

## XAML Style System

Style resources in `Meridian.Wpf/Styles/`:

| File | Contains |
| --- | --- |
| `ThemeTokens.xaml` | Semantic color tokens (`ConsoleTextPrimaryBrush`, `InfoColorBrush`, `ShellWindowBackgroundBrush`, etc.) |
| `ThemeSurfaces.xaml` | Panel and surface styles (`CardStyle`, etc.) |
| `ThemeControls.xaml` | Control styles (`PrimaryButtonStyle`, etc.). Shell navigation items use `ShellNavItemStyle`, declared in `Views/ShellRailControl.xaml` |
| `ThemeTypography.xaml` | Text styles (`PageTitleStyle`, `CardHeaderStyle`, `CardDescriptionStyle`) |
| `AppStyles.xaml` | Root merge dictionary |
| `Animations.xaml` | Shared transition animations |
| `IconResources.xaml` | Segoe Fluent Icons aliases |

---

## Workspace Shells

The WPF shell now projects seven root workspace capabilities: Trading, Portfolio, Accounting, Reporting, Strategy, Data, and Settings. Strategy keeps presentation state in view models backed by WPF-scoped presentation services; its page handles WPF lifecycle, docking, tone resources, and navigation forwarding. Trading and Data now live on the feature-owned desktop module spine under `src/Meridian.Wpf/Features/`: their shell view models own loading/error state, readiness and queue summaries, hero state, action resolution, and shell-context refresh requests while WPF code-behind is limited to lifecycle, dock hosting, tone resource application, and navigation forwarding.

Shell implementation now shares descriptor-driven infrastructure:

- `src/Meridian.Wpf/Features/` owns feature module registration; `TradingFeatureModule` registers the Trading shell page, state provider, view model, and presentation service, while `DataFeatureModule` registers the Data shell page, view model, snapshot service, and presentation adapter before catalog fallback registration fills in unmigrated pages
- `src/Meridian.Wpf/Shell/` owns route registry, page-content factory, shell navigation coordinator, and pane-host view-model seams for the desktop shell
- `WorkspaceShellPageBase<TStateProvider, TViewModel>` owns dock restore/save, fallback content, and pane opening
- `WorkspaceShellViewModelBase` carries shell command state
- `IWorkspaceShellStateProvider` and `WorkspaceShellState` translate active run, operating-context, and preset state into declarative default panes
- `ShellNavigationCatalog.Workspaces.cs` is the source of truth for default panes and preset layouts of `Portfolio`, `Accounting`, `Reporting`, and `Strategy`. The feature modules under `Features/Trading`, `Features/Data`, and `Features/Settings` own theirs

### `StrategyWorkspaceShellPage` (`Views/StrategyWorkspaceShellPage.xaml`)

**Purpose**: Single-page landing for the Strategy workspace. Shows the current strategy-cycle handoff, recent strategy runs, performance at a glance, and quick-links to Backtest, RunMat, Charts, and the run browser. `ResearchShell` remains a hidden compatibility alias for this page.

`StrategyWorkspaceShellViewModel` owns the shell's loading/error state, KPI text, desk-briefing hero, workflow blocker/evidence, active-run summary, briefing collections, command group, and action requests. `StrategyWorkspaceShellPresentationService` composes the existing run workspace, strategy briefing, watchlist, fund/operating context, shell context, workflow summary, and optional promotion services into immutable UI state without adding backend behavior. `StrategyWorkspaceShellPage.xaml.cs` stays limited to lifecycle, AvalonDock pane hosting, tone resource application, and forwarding view-model action requests to `NavigationService` or `OpenWorkspacePage`.

**Design zones**:

1. **Header** — Active strategy count, cumulative P&L across completed runs, last-run timestamp
2. **Desk briefing hero** — Current cycle focus, blocker, and next handoff projected from workflow + active-run state
3. **Market Briefing** — Pinned insights, watchlists, change feed, and saved comparisons
4. **Run Studio + Recent Runs** — Run context, inspector guidance, and the run-history rail
5. **Promotion Pipeline** — Candidates for paper promotion (sourced from `StrategyRunPromotionState`)

### `ChartingPage` (`Views/ChartingPage.xaml`)

`ChartingPageViewModel` owns chart setup presentation state for symbol, timeframe, date range,
indicator toggles, refresh command enablement, and the setup-readiness card. The page should stay
limited to rendering the toolbar, chart panels, and loading overlay; avoid reintroducing page event
handlers for toolbar selection, date validation, indicator state, or refresh readiness.

### `TradingWorkspaceShellPage` (`Features/Trading/Shell/TradingWorkspaceShellPage.xaml`)

**Purpose**: Single-page landing for the Trading workspace. Shows live execution state, active paper/live positions, and a compact promotion/audit/validation status card for the active run or aggregate workspace posture.

**Design zones**:

1. **Header** — Active fund context and active run summary
2. **Desk briefing hero** — Current desk focus, readiness tone, and one next handoff projected from workflow + operator-readiness state
3. **Workbench rail** — Active positions plus capital and risk inspector cards for the current trading posture
4. **KPI strip and support lanes** — Active paper/live run counts, total equity, and supporting market-core / audit quick actions

Replay and collection-session review stay on their owning Data and Accounting pages until the trading shell has a proven need for another deep-review lane.

### `DataWorkspaceShellPage` (`Features/Data/Shell/DataWorkspaceShellPage.xaml`)

**Purpose**: Operational cockpit for provider readiness, backfill pressure, storage posture, collection sessions, and export delivery.

**Data composition**:

1. `DataWorkspaceShellSnapshotService` loads provider catalog/status, backfill health, resumable checkpoints, execution history, schedules, storage stats/health, active and recent collection sessions, persisted export jobs, and notification history.
2. `DataWorkspaceShellPresentationService` adapts the `DataWorkspacePresentationBuilder` projection into immutable shell presentation state.
3. `DataWorkspaceShellViewModel` owns loading/error states, command group, hero state, queue state, recent operations, summary values, and action resolution for retry, context switching, navigation commands, and dock-pane opens.
4. `DataWorkspaceShellPage.xaml.cs` forwards view-model action requests to `NavigationService` or `OpenWorkspacePage` and applies WPF-only visual resources such as tone brushes and queue-state visibility.

**Design zones**:

1. **Context strip** — Scope, freshness, backfill review state, and critical blockers derived from live operational state instead of static labels.
2. **Next-handoff card** — One priority CTA selected from provider, storage, backfill, export, or active-session posture, with a target label and optional secondary action.
3. **Queue boards** — Provider health, backfill queue/session state, storage posture, and export job visibility.
4. **Recent operations rail** — Latest session, resumable backfill, export run, or alert-linked notification with a deep link back into the owning page.
5. **Support surfaces** — Fast open buttons for Providers, Backfill, Symbols, Storage, Collection Sessions, Data Export, Schedules, and Package Manager.

---

## Build

From the repository root on Windows with PowerShell 7 and the SDK in `global.json`:

```powershell
# Restore, build the full desktop, and run the focused desktop workflow tests
pwsh -NoProfile -ExecutionPolicy Bypass -File scripts/dev/validate-wpf-dev.ps1 -Restore

# Shared UI services have a separate cross-platform test project
python build/python/cli/buildctl.py test --project tests/Meridian.Ui.Tests/Meridian.Ui.Tests.csproj --queue
```

Use the [desktop testing guide](desktop-testing-guide.md) for prerequisites, full-suite filters,
expected artifacts, and failure recovery. `EnableWindowsTargeting=true` does not make the desktop
runnable on Linux/macOS or enable WPF source in the project's non-Windows stub.

### Common errors

| Error | Fix |
| --- | --- |
| NETSDK1100 | Add `/p:EnableWindowsTargeting=true` on non-Windows hosts |
| `NU1008` | Remove `Version="..."` from any `<PackageReference>` — versions live in `Directory.Packages.props` |
| Page not found at runtime | Ensure the page has a `ShellNavigationCatalog` entry with the correct `PageType`, and that `AddMeridianWpfShell()` is active in `App.ConfigureServices()` |

---

## Testing

| Test project | Covers |
| --- | --- |
| `Meridian.Wpf.Tests` | Windows WPF services and shell projections: navigation, configuration, connection, InfoBar, keyboard, RunMat, Data shell projection, operator inbox actions |
| `Meridian.Ui.Tests` | Shared services: ApiClient, backfill, charting, watchlist, data quality, strategy-run drill-ins |

Run with:

```bash
make desktop-test
```

---

## Contributing

1. **Register new shell pages** by adding one `ShellNavigationCatalog` entry; add a workspace pane definition only if the page belongs in a default dock layout
2. **Add command palette entry** in `CommandPaletteService.RegisterDefaultCommands()` — include workspace label in the `pageTag` argument so `BuildNavigationDescription` resolves correctly
3. **Follow MVVM patterns** — all data logic in ViewModels; code-behind restricted to UI event wiring and shell-specific visual concerns
4. **Event cleanup** — always unsubscribe in the page's `Unloaded` handler (`OnPageUnloaded`)
5. **Use shared contracts** — workstation read models live in `Meridian.Contracts.Workstation`; never duplicate DTO types in the WPF project

---

## Related Documentation

- [`wpf-web-ui-alignment-plan.md`](../engineering/plans/wpf-web-ui-alignment-plan.md) — WPF ↔ web-UI parity matrix and closure sequence (`W8-WPF-PARITY-001`)
- [`docs/architecture/desktop-layers.md`](../architecture/desktop-layers.md) — Layer boundaries
- [`docs/development/desktop-testing-guide.md`](./desktop-testing-guide.md) — Testing procedures
- [`archive/docs/plans/desktop-ui-workflow-acceptance-matrix.md`](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/desktop-ui-workflow-acceptance-matrix.md) — Wave 2-to-4 desktop acceptance lanes, shared-contract checks, and evidence rules
- [Desktop Platform Improvements archive](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/assessments/desktop-platform-improvements-implementation-guide.md) — Historical platform improvement assessment; use current engineering/operator docs and source evidence for active implementation guidance
- [`docs/development/ui-fixture-mode-guide.md`](./ui-fixture-mode-guide.md) — Offline / fixture mode development
- [`docs/roadmap/README.md`](../roadmap/README.md) — Desktop items in the project roadmap
- [`docs/development/policies/desktop-support-policy.md`](./policies/desktop-support-policy.md) — Contribution requirements
