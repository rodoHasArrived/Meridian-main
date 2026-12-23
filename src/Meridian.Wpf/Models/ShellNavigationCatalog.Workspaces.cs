using Meridian.Wpf.Copy;
using Meridian.Wpf.Features.Portfolio.Shell;
using Meridian.Wpf.Features.Reporting.Shell;
using Meridian.Wpf.Features.Settings.Shell;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels;
using Meridian.Wpf.Views;

namespace Meridian.Wpf.Models;

public static partial class ShellNavigationCatalog
{
    public static IReadOnlyList<WorkspaceShellDescriptor> Workspaces
        => WorkspaceCapabilities.Select(static capability => capability.Workspace).ToArray();

    internal static WorkspaceCapabilityDescriptor BuildPortfolioCapability()
        => BuildCapability(WorkspaceCopyCatalog.Portfolio.Descriptor, "PortfolioShell", PortfolioWorkspaceShellDefinition, PortfolioPages);

    internal static WorkspaceCapabilityDescriptor BuildAccountingCapability()
        => BuildCapability(WorkspaceCopyCatalog.Accounting.Descriptor, "AccountingShell", AccountingWorkspaceShellDefinition, AccountingPages);

    internal static WorkspaceCapabilityDescriptor BuildReportingCapability()
        => BuildCapability(WorkspaceCopyCatalog.Reporting.Descriptor, "ReportingShell", ReportingWorkspaceShellDefinition, ReportingPages);

    internal static WorkspaceCapabilityDescriptor BuildStrategyCapability()
        => BuildCapability(WorkspaceCopyCatalog.Strategy.Descriptor, "StrategyShell", StrategyWorkspaceShellDefinition, StrategyPages);

    internal static IReadOnlyList<WorkspaceCapabilityDescriptor> BuildFallbackWorkspaceCapabilities(
        IReadOnlyCollection<string>? featureOwnedWorkspaceIds = null)
    {
        var capabilities = new[]
        {
            BuildPortfolioCapability(),
            BuildAccountingCapability(),
            BuildReportingCapability(),
            BuildStrategyCapability()
        };

        if (featureOwnedWorkspaceIds is null || featureOwnedWorkspaceIds.Count == 0)
        {
            return capabilities;
        }

        return capabilities
            .Where(capability => !featureOwnedWorkspaceIds.Contains(capability.Workspace.Id, StringComparer.OrdinalIgnoreCase))
            .ToArray();
    }

    internal static WorkspaceCapabilityDescriptor BuildCapability(
        WorkspaceDescriptorCopy copy,
        string homePageTag,
        WorkspaceShellDefinition shellDefinition,
        IReadOnlyList<ShellPageDescriptor> pages)
        => new(
            new WorkspaceShellDescriptor(
                Id: copy.Id,
                Title: copy.Title,
                Description: copy.Description,
                Summary: copy.Summary,
                HomePageTag: homePageTag,
                TileSummary: copy.TileSummary),
            shellDefinition,
            pages);

    private static readonly ShellPageDescriptor[] PortfolioPages =
    [
        Page<PortfolioWorkspaceShellPage>("PortfolioShell", "Portfolio Workspace", "See what the portfolio holds, what it is worth, and how current the prices are.", "portfolio", "Launchpad", "\uE821", 0, ShellNavigationVisibilityTier.Primary, ["portfolio", "home", "workspace", "accounts"], ["AccountPortfolio", "AggregatePortfolio", "FundPortfolio", "FundAccounts"]),
        Page<AccountPortfolioPage>("AccountPortfolio", "Account portfolio", "Review account positions and allocation changes.", "portfolio", "Accounts", "\uE821", 10, ShellNavigationVisibilityTier.Primary, ["account", "portfolio", "review"], ["AggregatePortfolio", "FundPortfolio", "PositionBlotter"]),
        Page<AggregatePortfolioPage>("AggregatePortfolio", "Aggregate portfolio", "Monitor exposure across all accounts.", "portfolio", "Accounts", "\uE821", 20, ShellNavigationVisibilityTier.Primary, ["aggregate", "portfolio", "monitor"], ["AccountPortfolio", "FundPortfolio", "RunPortfolio"]),
        Page<RunPortfolioPage>("RunPortfolio", "Run portfolio", "Review holdings, exposures, and weights for the selected run.", "portfolio", "Run Inspectors", "\uE821", 30, ShellNavigationVisibilityTier.Primary, ["portfolio", "positions", "review"], ["RunLedger", "RunCashFlow", "AccountingShell"], ["PortfolioInspector"]),
        Page<FinancialRecordExplorerPage>("PortfolioExplorer", "Portfolio explorer", "Inspect portfolio positions, run evidence, security coverage, and proof relationships.", "portfolio", "Run Inspectors", "\uE821", 35, ShellNavigationVisibilityTier.Secondary, ["portfolio explorer", "financial record", "proof", "positions"], ["RunPortfolio", "AccountPortfolio", "SecurityInstrumentExplorer", "RunLedger"]),
        Page<FundLedgerPage>("FundPortfolio", "Fund portfolio", "Inspect fund-scoped positions and exposure detail.", "portfolio", "Fund", "\uE821", 40, ShellNavigationVisibilityTier.Secondary, ["fund portfolio", "exposure"], ["FundAccounts", "FundCashFinancing", "AggregatePortfolio", "PortfolioExplorer"]),
        Page<FundAccountsPage>("FundAccounts", "Fund accounts", "Inspect account balances, routing, and reconciliation readiness.", "portfolio", "Fund", "\uE8C7", 50, ShellNavigationVisibilityTier.Secondary, ["accounts", "balances"], ["FundPortfolio", "FundBanking", "FundReconciliation"]),
        Page<PortfolioImportPage>("PortfolioImport", "Portfolio import", "Import external portfolio snapshots for reconciliation.", "portfolio", "Import", "\uE8B5", 60, ShellNavigationVisibilityTier.Secondary, ["import", "portfolio", "reconcile"], ["AccountPortfolio", "FundPortfolio", "Symbols", "Backtest", "LeanIntegration", "LiveData", "RunLedger"]),
        Page<WholeUnitAllocationPage>("WholeUnitAllocation", "Whole quantities", "Size target weights into whole quantities that settled cash can pay for.", "portfolio", "Planning", "\uE8EF", 62, ShellNavigationVisibilityTier.Secondary, ["allocation", "whole units", "quantities", "target weights", "rebalance", "cash"], ["AccountPortfolio", "AggregatePortfolio", "RunPortfolio"]),
        Page<ObligationAgendaPage>("ObligationAgenda", "Obligations", "Review due and overdue loan, bond, dividend, capital-call and intercompany obligations.", "portfolio", "Specialty", "\uE787", 65, ShellNavigationVisibilityTier.Secondary, ["obligations", "agenda", "debt service", "coupon income", "dividends", "capital calls", "overdue"], ["DirectLending", "FundPortfolio", "AccountingShell"]),
        Page<DirectLendingPage>("DirectLending", "Direct lending", "Review lending positions and configure credit workflows.", "portfolio", "Specialty", "\uE8C7", 70, ShellNavigationVisibilityTier.Overflow, ["lending", "credit", "configure"], ["FundPortfolio", "AccountingShell"])
    ];

    private static readonly WorkspaceShellDefinition TradingWorkspaceShellDefinition =
        new(
            WorkspaceId: WorkspaceCopyCatalog.Trading.WorkspaceId,
            LayoutId: "trading-cockpit",
            DisplayName: WorkspaceCopyCatalog.Trading.Descriptor.ShellDisplayName,
            DefaultPanes:
            [
                Pane("LiveData", PaneDropAction.Replace),
                Pane("OrderBook", PaneDropAction.SplitLeft),
                Pane("PositionBlotter", PaneDropAction.SplitRight),
                Pane("RunRisk", PaneDropAction.SplitBelow),
                Pane("TradingHours", PaneDropAction.OpenTab)
            ],
            PresetPanes: new Dictionary<string, IReadOnlyList<WorkspacePaneDefinition>>(StringComparer.OrdinalIgnoreCase)
            {
                ["__workbench__"] =
                [
                    Pane("LiveData", PaneDropAction.Replace),
                    Pane("OrderBook", PaneDropAction.SplitLeft),
                    Pane("PositionBlotter", PaneDropAction.SplitRight),
                    Pane("RunRisk", PaneDropAction.SplitBelow),
                    Pane("TradingHours", PaneDropAction.OpenTab, openWithoutBoundParameter: true)
                ]
            },
            ContextlessPanes: Array.Empty<WorkspacePaneDefinition>(),
            StateProviderType: typeof(TradingWorkspaceShellStateProvider),
            ViewModelType: typeof(TradingWorkspaceShellViewModel));

    private static readonly WorkspaceShellDefinition PortfolioWorkspaceShellDefinition =
        new(
            WorkspaceId: WorkspaceCopyCatalog.Portfolio.WorkspaceId,
            LayoutId: "portfolio-review",
            DisplayName: WorkspaceCopyCatalog.Portfolio.Descriptor.ShellDisplayName,
            DefaultPanes:
            [
                Pane("AccountPortfolio", PaneDropAction.Replace),
                Pane("AggregatePortfolio", PaneDropAction.SplitLeft),
                Pane("FundPortfolio", PaneDropAction.SplitRight),
                Pane("FundAccounts", PaneDropAction.SplitBelow)
            ],
            PresetPanes: new Dictionary<string, IReadOnlyList<WorkspacePaneDefinition>>(StringComparer.OrdinalIgnoreCase),
            ContextlessPanes: Array.Empty<WorkspacePaneDefinition>(),
            StateProviderType: typeof(PortfolioWorkspaceShellStateProvider),
            ViewModelType: typeof(PortfolioWorkspaceShellViewModel));

    private static readonly WorkspaceShellDefinition AccountingWorkspaceShellDefinition =
        new(
            WorkspaceId: WorkspaceCopyCatalog.Accounting.WorkspaceId,
            LayoutId: "accounting-workspace",
            DisplayName: WorkspaceCopyCatalog.Accounting.Descriptor.ShellDisplayName,
            DefaultPanes:
            [
                Pane("FundLedger", PaneDropAction.Replace),
                Pane("FundStructureSetup", PaneDropAction.OpenTab),
                Pane("FundReconciliation", PaneDropAction.SplitRight),
                Pane("FundTrialBalance", PaneDropAction.SplitBelow),
                Pane("FundAuditTrail", PaneDropAction.OpenTab)
            ],
            PresetPanes: new Dictionary<string, IReadOnlyList<WorkspacePaneDefinition>>(StringComparer.OrdinalIgnoreCase)
            {
                ["reconciliation-workbench"] =
                [
                    Pane("FundReconciliation", PaneDropAction.Replace),
                    Pane("FundTrialBalance", PaneDropAction.SplitLeft),
                    Pane("FundLedger", PaneDropAction.SplitBelow),
                    Pane("FundAuditTrail", PaneDropAction.OpenTab)
                ],
                ["accounting-review"] =
                [
                    Pane("FundLedger", PaneDropAction.Replace),
                    Pane("FundTrialBalance", PaneDropAction.SplitRight),
                    Pane("FundCashFinancing", PaneDropAction.SplitBelow),
                    Pane("FundAuditTrail", PaneDropAction.OpenTab)
                ]
            },
            ContextlessPanes:
            [
                Pane("FundLedger", PaneDropAction.Replace),
                Pane("FundTrialBalance", PaneDropAction.SplitRight),
                Pane("FundAuditTrail", PaneDropAction.SplitBelow)
            ],
            StateProviderType: typeof(AccountingWorkspaceShellStateProvider),
            ViewModelType: typeof(AccountingWorkspaceShellViewModel));

    private static readonly WorkspaceShellDefinition ReportingWorkspaceShellDefinition =
        new(
            WorkspaceId: WorkspaceCopyCatalog.Reporting.WorkspaceId,
            LayoutId: "reporting-workspace",
            DisplayName: WorkspaceCopyCatalog.Reporting.Descriptor.ShellDisplayName,
            DefaultPanes:
            [
                Pane("FundReportPack", PaneDropAction.Replace),
                Pane("ReportRunStatus", PaneDropAction.SplitLeft),
                Pane("ReportLineProvenanceExplorer", PaneDropAction.OpenTab),
                Pane("Dashboard", PaneDropAction.SplitBelow),
                Pane("AnalysisExport", PaneDropAction.SplitRight),
                Pane("ExportPresets", PaneDropAction.OpenTab)
            ],
            PresetPanes: new Dictionary<string, IReadOnlyList<WorkspacePaneDefinition>>(StringComparer.OrdinalIgnoreCase),
            ContextlessPanes: Array.Empty<WorkspacePaneDefinition>(),
            StateProviderType: typeof(ReportingWorkspaceShellStateProvider),
            ViewModelType: typeof(ReportingWorkspaceShellViewModel));

    private static readonly WorkspaceShellDefinition StrategyWorkspaceShellDefinition =
        new(
            WorkspaceId: WorkspaceCopyCatalog.Strategy.WorkspaceId,
            LayoutId: "strategy-studio",
            DisplayName: WorkspaceCopyCatalog.Strategy.Descriptor.ShellDisplayName,
            DefaultPanes:
            [
                Pane("Backtest", PaneDropAction.Replace),
                Pane("StrategyRuns", PaneDropAction.SplitLeft),
                Pane("RunDetail", PaneDropAction.SplitRight, WorkspacePaneParameterBinding.ActiveRunId, fallbackPageTag: "Charts", fallbackAction: PaneDropAction.SplitRight),
                Pane("RunMat", PaneDropAction.SplitBelow)
            ],
            PresetPanes: new Dictionary<string, IReadOnlyList<WorkspacePaneDefinition>>(StringComparer.OrdinalIgnoreCase)
            {
                ["strategy-compare"] =
                [
                    Pane("Backtest", PaneDropAction.Replace),
                    Pane("StrategyRuns", PaneDropAction.SplitLeft),
                    Pane("RunDetail", PaneDropAction.SplitRight, WorkspacePaneParameterBinding.ActiveRunId, openWithoutBoundParameter: true),
                    Pane("Charts", PaneDropAction.SplitBelow, WorkspacePaneParameterBinding.ActiveRunId, openWithoutBoundParameter: true)
                ]
            },
            ContextlessPanes: Array.Empty<WorkspacePaneDefinition>(),
            StateProviderType: typeof(StrategyWorkspaceShellStateProvider),
            ViewModelType: typeof(StrategyWorkspaceShellViewModel));

    private static readonly WorkspaceShellDefinition DataWorkspaceShellDefinition =
        new(
            WorkspaceId: WorkspaceCopyCatalog.Data.WorkspaceId,
            LayoutId: "data-workspace",
            DisplayName: WorkspaceCopyCatalog.Data.Descriptor.ShellDisplayName,
            DefaultPanes:
            [
                Pane("Provider", PaneDropAction.Replace),
                Pane("Backfill", PaneDropAction.SplitRight),
                Pane("Storage", PaneDropAction.SplitBelow),
                Pane("DataQuality", PaneDropAction.OpenTab)
            ],
            PresetPanes: new Dictionary<string, IReadOnlyList<WorkspacePaneDefinition>>(StringComparer.OrdinalIgnoreCase),
            ContextlessPanes: Array.Empty<WorkspacePaneDefinition>(),
            StateProviderType: typeof(DataWorkspaceShellStateProvider),
            ViewModelType: typeof(DataWorkspaceShellViewModel));

    private static readonly WorkspaceShellDefinition SettingsWorkspaceShellDefinition =
        new(
            WorkspaceId: WorkspaceCopyCatalog.Settings.WorkspaceId,
            LayoutId: "settings-workspace",
            DisplayName: WorkspaceCopyCatalog.Settings.Descriptor.ShellDisplayName,
            DefaultPanes:
            [
                Pane("Settings", PaneDropAction.Replace),
                Pane("Diagnostics", PaneDropAction.SplitRight),
                Pane("SystemHealth", PaneDropAction.SplitBelow),
                Pane("NotificationCenter", PaneDropAction.OpenTab)
            ],
            PresetPanes: new Dictionary<string, IReadOnlyList<WorkspacePaneDefinition>>(StringComparer.OrdinalIgnoreCase),
            ContextlessPanes: Array.Empty<WorkspacePaneDefinition>(),
            StateProviderType: typeof(SettingsWorkspaceShellStateProvider),
            ViewModelType: typeof(Meridian.Wpf.Features.Settings.Shell.SettingsWorkspaceShellViewModel));
}
