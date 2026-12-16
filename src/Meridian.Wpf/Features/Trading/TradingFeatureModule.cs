using Meridian.Core.Config;
using Meridian.Ui.Services;
using Meridian.Ui.Services.Services.Trading;
using Meridian.Wpf.Copy;
using Meridian.Wpf.Models;
using Meridian.Wpf.Shell.Services;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels;
using Meridian.Wpf.Views;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Wpf.Features.Trading;

/// <summary>
/// Registers trading desktop services and contributes the feature's navigation pages and workspace metadata.
/// </summary>
public sealed class TradingFeatureModule : IDesktopFeatureModule
{
    private static readonly IReadOnlyList<ShellPageDescriptor> Pages =
    [
        ShellPageRegistryBuilder.Page<TradingWorkspaceShellPage>("TradingShell", "Trading Workspace", "See your positions and open orders, and check whether the account is ready to trade.", "trading", "Desk", "\uE945", 0, ShellNavigationVisibilityTier.Primary, ["trading", "home", "workspace", "monitor"], ["LiveData", "OrderBook", "PositionBlotter", "RunRisk", "PortfolioShell", "Backtest"], ["TradingWorkspace"]),
        ShellPageRegistryBuilder.Page<LiveDataViewerPage>("LiveData", "Live data", "Monitor streaming quotes, venue state, and feed health.", "trading", "Market Feed", "\uE9D2", 10, ShellNavigationVisibilityTier.Primary, ["streaming", "market", "feed", "monitor"], ["OrderBook", "PositionBlotter", "Backtest", "LeanIntegration", "PortfolioImport"], ["LiveDataViewer"]),
        ShellPageRegistryBuilder.Page<OrderBookPage>("OrderBook", "Order book", "Review depth and quote quality before sending orders.", "trading", "Market Feed", "\uE8FD", 20, ShellNavigationVisibilityTier.Primary, ["order book", "depth", "quotes"], ["LiveData", "PositionBlotter"]),
        ShellPageRegistryBuilder.Page<PositionBlotterPage>("PositionBlotter", "Position blotter", "Review open positions and realized or unrealized P&L.", "trading", "Execution", "\uE8FD", 30, ShellNavigationVisibilityTier.Primary, ["positions", "blotter", "pnl", "review"], ["AccountPortfolio", "RunRisk", "RunLedger", "FundPortfolio"], ["Blotter"]),
        ShellPageRegistryBuilder.Page<WorkingOrdersPage>("WorkingOrders", "Working orders", "Review working orders by origin and preview what pausing or stopping a strategy does.", "trading", "Execution", "\uE8A1", 35, ShellNavigationVisibilityTier.Secondary, ["working orders", "open orders", "origin", "pause", "stop", "strategy"], ["PositionBlotter", "RunRisk", "TradingShell"]),
        ShellPageRegistryBuilder.Page<RunRiskPage>("RunRisk", "Run risk", "Monitor risk metrics, limits, and drawdown alerts.", "trading", "Execution", "\uE7BA", 40, ShellNavigationVisibilityTier.Primary, ["risk", "limits", "monitor"], ["PositionBlotter", "RunLedger", "AccountingShell"]),
        ShellPageRegistryBuilder.Page<TradingHoursPage>("TradingHours", "Trading hours", "Review market sessions and schedule coverage before execution.", "trading", "Execution", "\uE823", 50, ShellNavigationVisibilityTier.Secondary, ["calendar", "hours", "sessions", "review"], ["LiveData", "OrderBook"])
    ];

    public void Register(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // The desk safety commands' route to the shared execution service. Registered here rather
        // than left optional so a composed Trading feature always has one: the presentation
        // service treats an absent client as a command that did not send, which is honest but is
        // not a state a real workstation should be in.
        services.AddSingleton<IExecutionSafetyControlClient, ExecutionSafetyControlClient>();
        services.AddSingleton<TradingSafetyCommandService>();
        services.AddWorkspaceScoped<TradingWorkspaceShellPresentationService>();
        services.AddTransient<PaperSessionReconciliationViewModel>();
        services.AddTransient<TradingWorkspaceShellStateProvider>();
        services.AddTransient<TradingWorkspaceShellViewModel>();
        services.AddTransient<TradingWorkspaceShellPage>();
        services.AddTransient<RunRiskViewModel>();
        // Read-only working orders and the server's pause/stop preview; no command is sent from this page.
        services.AddSingleton<IWorkstationTradingOversightApiClient, WorkstationTradingOversightApiClient>();
        services.AddTransient(static sp => new WorkingOrdersViewModel(sp.GetService<IWorkstationTradingOversightApiClient>()));
        services.AddTransient<WorkingOrdersPage>();
    }

    public IReadOnlyList<ShellPageDescriptor> DescribePages() => Pages;

    public IReadOnlyList<FeatureCapabilityDescriptor> DeclareCapabilities() =>
        FeatureCapabilityCatalog.Trading;

    public WorkspaceCapabilityDescriptor DescribeWorkspace()
        => ShellNavigationCatalog.BuildCapability(
            WorkspaceCopyCatalog.Trading.Descriptor,
            "TradingShell",
            new WorkspaceShellDefinition(
                WorkspaceId: WorkspaceCopyCatalog.Trading.WorkspaceId,
                LayoutId: "trading-cockpit",
                DisplayName: WorkspaceCopyCatalog.Trading.Descriptor.ShellDisplayName,
                DefaultPanes:
                [
                    ShellPageRegistryBuilder.Pane("LiveData", PaneDropAction.Replace),
                    ShellPageRegistryBuilder.Pane("OrderBook", PaneDropAction.SplitLeft),
                    ShellPageRegistryBuilder.Pane("PositionBlotter", PaneDropAction.SplitRight),
                    ShellPageRegistryBuilder.Pane("RunRisk", PaneDropAction.SplitBelow),
                    ShellPageRegistryBuilder.Pane("TradingHours", PaneDropAction.OpenTab)
                ],
                PresetPanes: new Dictionary<string, IReadOnlyList<WorkspacePaneDefinition>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["__workbench__"] =
                    [
                        ShellPageRegistryBuilder.Pane("LiveData", PaneDropAction.Replace),
                        ShellPageRegistryBuilder.Pane("OrderBook", PaneDropAction.SplitLeft),
                        ShellPageRegistryBuilder.Pane("PositionBlotter", PaneDropAction.SplitRight),
                        ShellPageRegistryBuilder.Pane("RunRisk", PaneDropAction.SplitBelow),
                        ShellPageRegistryBuilder.Pane("TradingHours", PaneDropAction.OpenTab, openWithoutBoundParameter: true)
                    ]
                },
                ContextlessPanes: Array.Empty<WorkspacePaneDefinition>(),
                StateProviderType: typeof(TradingWorkspaceShellStateProvider),
                ViewModelType: typeof(TradingWorkspaceShellViewModel)),
            Pages);
}
