using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Workstation;
using Meridian.Wpf.Models;
using Meridian.Wpf.Services;
using Meridian.Wpf.Workstation.Models;

namespace Meridian.Wpf.ViewModels;

/// <summary>A single row in the comparison diff table.</summary>
public sealed record ComparisonRow(string Label, string ValueA, string ValueB);

/// <summary>
/// Loads strategy runs, filters by mode, and coordinates selection and run comparison.
/// </summary>
public sealed class StrategyRunBrowserViewModel : BindableBase
{
    private readonly StrategyRunWorkspaceService _runService;
    private readonly NavigationService _navigationService;
    private readonly WorkspaceService _workspaceService;
    private readonly List<StrategyRunSummary> _allRuns = new();
    private object? _parameter;
    private StrategyRunsNavigationContext? _navigationContext;
    private bool _isInitialized;

    public object? Parameter
    {
        get => _parameter;
        set
        {
            if (!SetProperty(ref _parameter, value))
                return;

            _navigationContext = value switch
            {
                StrategyRunsNavigationContext context => context,
                string strategyId when !string.IsNullOrWhiteSpace(strategyId) => new StrategyRunsNavigationContext(StrategyId: strategyId),
                _ => null
            };

            if (_isInitialized)
                _ = RefreshAsync();
        }
    }

    public ObservableCollection<StrategyRunSummary> Runs { get; } = [];
    public WorkstationTableModel<StrategyRunSummary> RunsTable { get; }
    public IReadOnlyList<string> ModeFilters { get; } = ["All", "Backtest", "Paper", "Live"];

    private StrategyRunSummary? _selectedRun;
    public StrategyRunSummary? SelectedRun
    {
        get => _selectedRun;
        set
        {
            if (SetProperty(ref _selectedRun, value))
            {
                RaisePropertyChanged(nameof(CanOpenSelectedRun));
                RaisePropertyChanged(nameof(CanCompareRuns));
                RaiseSelectionPresentationChanged();
                RaiseComparisonPickerStateChanged();
                NotifyCommandsChanged();
            }
        }
    }

    private StrategyRunSummary? _comparisonRun;
    /// <summary>
    /// The second run selected for cross-mode comparison.
    /// When both <see cref="SelectedRun"/> and this are set, <see cref="CompareRunsCommand"/> is enabled.
    /// </summary>
    public StrategyRunSummary? ComparisonRun
    {
        get => _comparisonRun;
        set
        {
            if (SetProperty(ref _comparisonRun, value))
            {
                RaisePropertyChanged(nameof(CanCompareRuns));
                RaiseSelectionPresentationChanged();
                RaiseComparisonPickerStateChanged();
                NotifyCommandsChanged();
            }
        }
    }

    private IReadOnlyList<RunComparisonDto>? _comparisonResult;
    /// <summary>Populated after <see cref="CompareRunsCommand"/> completes.</summary>
    public IReadOnlyList<RunComparisonDto>? ComparisonResult
    {
        get => _comparisonResult;
        private set
        {
            if (SetProperty(ref _comparisonResult, value))
            {
                RaisePropertyChanged(nameof(IsComparisonVisible));
                RaisePropertyChanged(nameof(ComparisonRows));
                RaisePropertyChanged(nameof(ComparisonPanelDetail));
                RaisePropertyChanged(nameof(ComparisonPlaceholderText));
                RaisePropertyChanged(nameof(ReplayComparisonWarnings));
            }
        }
    }

    /// <summary><c>true</c> when a comparison result is available to display.</summary>
    public bool IsComparisonVisible => ComparisonResult is { Count: > 0 };

    public IReadOnlyList<string> ReplayComparisonWarnings
    {
        get
        {
            var backtests = ComparisonResult?.Where(row => row.Mode == StrategyRunMode.Backtest).ToArray() ?? [];
            return [.. StrategyRunContractCompatibility.DescribeSourceMixDifferences(backtests.Select(row => row.SourceMixHash).ToArray()),
                .. StrategyRunContractCompatibility.DescribeSecurityInputDifferences(backtests.Select(row => row.SecurityInputsHash).ToArray())];
        }
    }

    /// <summary>Flat metric rows suitable for binding in the comparison diff panel.</summary>
    public IReadOnlyList<ComparisonRow> ComparisonRows
    {
        get
        {
            if (ComparisonResult is not { Count: >= 2 })
            {
                return Array.Empty<ComparisonRow>();
            }

            var a = ComparisonResult[0];
            var b = ComparisonResult[1];

            return
            [
                new ComparisonRow("Strategy",        a.StrategyName,                                    b.StrategyName),
                new ComparisonRow("Mode",             a.Mode.ToString(),                                 b.Mode.ToString()),
                new ComparisonRow("Net PnL",          FormatDecimal(a.NetPnl, "C2"),                    FormatDecimal(b.NetPnl, "C2")),
                new ComparisonRow("Total Return",     FormatDecimal(a.TotalReturn, "P2"),               FormatDecimal(b.TotalReturn, "P2")),
                new ComparisonRow("Ann. Return",      FormatDecimal(a.AnnualizedReturn, "P2"),          FormatDecimal(b.AnnualizedReturn, "P2")),
                new ComparisonRow("Final Equity",     FormatDecimal(a.FinalEquity, "C2"),               FormatDecimal(b.FinalEquity, "C2")),
                new ComparisonRow("Sharpe",           FormatDouble(a.SharpeRatio, "F3"),                FormatDouble(b.SharpeRatio, "F3")),
                new ComparisonRow("Sortino",          FormatDouble(a.SortinoRatio, "F3"),               FormatDouble(b.SortinoRatio, "F3")),
                new ComparisonRow("Calmar",           FormatDouble(a.CalmarRatio, "F3"),                FormatDouble(b.CalmarRatio, "F3")),
                new ComparisonRow("Max Drawdown",     FormatDecimal(a.MaxDrawdown, "C2"),               FormatDecimal(b.MaxDrawdown, "C2")),
                new ComparisonRow("Max DD %",         FormatDecimal(a.MaxDrawdownPercent, "P2"),        FormatDecimal(b.MaxDrawdownPercent, "P2")),
                new ComparisonRow("DD Recovery",      FormatDays(a.MaxDrawdownRecoveryDays),             FormatDays(b.MaxDrawdownRecoveryDays)),
                new ComparisonRow("Profit Factor",    FormatDouble(a.ProfitFactor, "F2"),               FormatDouble(b.ProfitFactor, "F2")),
                new ComparisonRow("Win Rate",         FormatDouble(a.WinRate, "P1"),                    FormatDouble(b.WinRate, "P1")),
                new ComparisonRow("Total Trades",     a.TotalTrades.ToString(),                         b.TotalTrades.ToString()),
                new ComparisonRow("Fills",            a.FillCount.ToString(),                           b.FillCount.ToString()),
                new ComparisonRow("Commissions",      FormatDecimal(a.TotalCommissions, "C2"),          FormatDecimal(b.TotalCommissions, "C2")),
                new ComparisonRow("XIRR",             FormatDouble(a.Xirr, "P2"),                       FormatDouble(b.Xirr, "P2")),
                new ComparisonRow("Parent Run",       a.ParentRunId ?? "—",                             b.ParentRunId ?? "—"),
            ];
        }
    }

    private static string FormatDays(int? value) => value.HasValue ? $"{value.Value}d" : "—";

    private static string FormatDecimal(decimal? value, string format) =>
        value.HasValue ? value.Value.ToString(format) : "—";

    private static string FormatDouble(double? value, string format) =>
        value.HasValue ? value.Value.ToString(format) : "—";

    private string _searchText = string.Empty;
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                _workspaceService.UpdatePageFilterState("StrategyRuns", "SearchText", value);
                ApplyFilters();
            }
        }
    }

    private string _selectedModeFilter = "All";
    public string SelectedModeFilter
    {
        get => _selectedModeFilter;
        set
        {
            if (SetProperty(ref _selectedModeFilter, value))
            {
                _workspaceService.UpdatePageFilterState("StrategyRuns", "ModeFilter", value);
                ApplyFilters();
            }
        }
    }

    private string _statusText = "Loading strategy runs...";
    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public bool HasActiveFilters =>
        !string.IsNullOrWhiteSpace(SearchText) ||
        !string.Equals(SelectedModeFilter, "All", StringComparison.OrdinalIgnoreCase);

    public bool IsEmptyStateVisible => Runs.Count == 0;

    public bool HasFilterRecoveryAction =>
        _allRuns.Count > 0 &&
        Runs.Count == 0 &&
        HasActiveFilters;

    public string RunScopeText
    {
        get
        {
            if (_allRuns.Count == 0)
                return "No recorded runs";

            if (Runs.Count == _allRuns.Count)
                return FormatRunCount(_allRuns.Count, "recorded");

            return $"{Runs.Count} visible of {FormatRunCount(_allRuns.Count, "recorded")}";
        }
    }

    public string EmptyStateTitle
    {
        get
        {
            if (_allRuns.Count == 0)
                return "No strategy runs recorded yet";

            if (HasActiveFilters)
                return "No strategy runs match the current filters";

            return "No strategy runs to display";
        }
    }

    public string EmptyStateDetail
    {
        get
        {
            if (_allRuns.Count == 0)
            {
                return !string.IsNullOrWhiteSpace(_navigationContext?.StrategyId)
                    ? $"Complete a backtest or paper session for {_navigationContext.StrategyId} to populate this browser."
                    : "Complete a backtest or paper session to populate this browser.";
            }

            if (HasActiveFilters)
                return $"Reset filters to show {FormatRunCount(_allRuns.Count, "recorded")}.";

            return "Refresh the browser after recording runs.";
        }
    }

    public bool CanOpenSelectedRun => SelectedRun is not null;

    /// <summary><c>true</c> when two distinct runs are selected and ready to compare.</summary>
    public bool CanCompareRuns =>
        SelectedRun is not null &&
        ComparisonRun is not null &&
        !string.Equals(SelectedRun.RunId, ComparisonRun.RunId, StringComparison.Ordinal);

    public bool CanChooseComparisonRun =>
        SelectedRun is not null &&
        Runs.Any(run => !string.Equals(run.RunId, SelectedRun.RunId, StringComparison.Ordinal));

    public string ComparisonGuidanceText
    {
        get
        {
            if (Runs.Count == 0)
            {
                return _allRuns.Count > 0
                    ? "Reset filters to choose comparison runs from the recorded library."
                    : "Record at least two strategy runs before comparing results.";
            }

            if (SelectedRun is null)
                return "Select a primary run before choosing a comparison.";

            if (!CanChooseComparisonRun)
                return "Only one visible run is available. Adjust filters or record another run before comparing.";

            if (ComparisonRun is null)
                return $"Choose a second run to compare with {SelectedRun.StrategyName}.";

            if (string.Equals(SelectedRun.RunId, ComparisonRun.RunId, StringComparison.Ordinal))
                return "Choose a different run than the selected primary run.";

            return $"Ready to compare {SelectedRun.StrategyName} against {ComparisonRun.StrategyName}.";
        }
    }

    public string SelectionText
    {
        get
        {
            if (SelectedRun is null)
            {
                return "No strategy run selected";
            }

            if (ComparisonRun is not null &&
                !string.Equals(SelectedRun.RunId, ComparisonRun.RunId, StringComparison.Ordinal))
            {
                return $"{SelectedRun.StrategyName} vs {ComparisonRun.StrategyName}";
            }

            return SelectedRun.StrategyName;
        }
    }

    public string SelectionDetail
    {
        get
        {
            if (SelectedRun is null)
            {
                return "Select a run to stage compare, detail, and inspector surfaces from the retained Strategy lane.";
            }

            return $"{SelectedRun.Mode} · {SelectedRun.Status} · {SelectedRun.Engine}. {ComparisonGuidanceText}";
        }
    }

    public string SelectionContextText
    {
        get
        {
            if (SelectedRun is null)
            {
                return "Strategy lane selection is empty. Refresh or clear filters to repopulate the retained run library.";
            }

            var scope = !string.IsNullOrWhiteSpace(SelectedRun.FundDisplayName)
                ? SelectedRun.FundDisplayName
                : !string.IsNullOrWhiteSpace(SelectedRun.DatasetReference)
                    ? SelectedRun.DatasetReference
                    : !string.IsNullOrWhiteSpace(SelectedRun.FeedReference)
                        ? SelectedRun.FeedReference
                        : "Unassigned scope";
            var marketData = SelectedRun.Reproducibility switch
            {
                StrategyRunReproducibility.Sealed => " · Sealed market data",
                StrategyRunReproducibility.Mutable => " · Mutable market data (not reproducible by construction)",
                _ => string.Empty
            };
            return $"Run {SelectedRun.RunId} · {scope}{marketData} · Updated {SelectedRun.LastUpdatedAt:g}";
        }
    }

    public string SelectedRunPerformanceText
        => SelectedRun is null
            ? "Net P&L, return, equity, and fill posture will appear here when a run is selected."
            : $"{FormatDecimal(SelectedRun.NetPnl, "C2")} net P&L · {FormatDecimal(SelectedRun.TotalReturn, "P2")} return · {FormatDecimal(SelectedRun.FinalEquity, "C2")} final equity · {SelectedRun.FillCount} fills";

    public string SelectedRunEvidenceText
    {
        get
        {
            if (SelectedRun is null)
            {
                return "Portfolio, ledger, audit, and promotion evidence remain attached to the selected run.";
            }

            var evidence = new List<string>();
            if (!string.IsNullOrWhiteSpace(SelectedRun.PortfolioId))
            {
                evidence.Add($"Portfolio {SelectedRun.PortfolioId}");
            }

            if (!string.IsNullOrWhiteSpace(SelectedRun.LedgerReference))
            {
                evidence.Add($"Ledger {SelectedRun.LedgerReference}");
            }

            if (!string.IsNullOrWhiteSpace(SelectedRun.AuditReference))
            {
                evidence.Add($"Audit {SelectedRun.AuditReference}");
            }

            if (SelectedRun.Promotion is not null &&
                SelectedRun.Promotion.State != StrategyRunPromotionState.None)
            {
                evidence.Add($"Promotion {SelectedRun.Promotion.State}");
            }

            return evidence.Count > 0
                ? string.Join(" · ", evidence)
                : "Portfolio, ledger, audit, and promotion evidence will appear as the run matures.";
        }
    }

    public string ComparisonHeaderAText
        => SelectedRun is null
            ? "Primary run"
            : $"{SelectedRun.StrategyName} ({SelectedRun.Mode})";

    public string ComparisonHeaderBText
        => ComparisonRun is null
            ? "Comparison run"
            : $"{ComparisonRun.StrategyName} ({ComparisonRun.Mode})";

    public string ComparisonPanelDetail
        => IsComparisonVisible
            ? $"Detailing shared comparison evidence for {ComparisonHeaderAText} and {ComparisonHeaderBText}."
            : CanCompareRuns
                ? $"Ready to compare {ComparisonHeaderAText} against {ComparisonHeaderBText}."
                : ComparisonGuidanceText;

    public string ComparisonPlaceholderText
        => IsComparisonVisible ? string.Empty : ComparisonGuidanceText;

    public IAsyncRelayCommand RefreshCommand { get; }
    public IRelayCommand OpenDetailCommand { get; }
    public IRelayCommand OpenPortfolioCommand { get; }
    public IRelayCommand OpenLedgerCommand { get; }
    public IAsyncRelayCommand CompareRunsCommand { get; }
    public IRelayCommand ClearComparisonCommand { get; }
    public IRelayCommand ClearRunFiltersCommand { get; }

    internal StrategyRunBrowserViewModel(
        StrategyRunWorkspaceService runService,
        NavigationService navigationService,
        WorkspaceService workspaceService)
    {
        _runService = runService;
        _navigationService = navigationService;
        _workspaceService = workspaceService;
        RunsTable = BuildRunsTable(Runs);

        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        OpenDetailCommand = new RelayCommand(OpenDetail, () => CanOpenSelectedRun);
        OpenPortfolioCommand = new RelayCommand(OpenPortfolio, () => CanOpenSelectedRun);
        OpenLedgerCommand = new RelayCommand(OpenLedger, () => CanOpenSelectedRun);
        CompareRunsCommand = new AsyncRelayCommand(ExecuteCompareAsync, () => CanCompareRuns);
        ClearComparisonCommand = new RelayCommand(ClearComparison);
        ClearRunFiltersCommand = new RelayCommand(ClearRunFilters, () => HasActiveFilters);
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        _isInitialized = true;
        SearchText = _workspaceService.GetPageFilterState("StrategyRuns", "SearchText") ?? string.Empty;
        SelectedModeFilter = _workspaceService.GetPageFilterState("StrategyRuns", "ModeFilter") ?? "All";
        await RefreshAsync(ct);
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        var runs = await _runService.GetRunsAsync(_navigationContext?.StrategyId, ct);

        _allRuns.Clear();
        _allRuns.AddRange(runs);

        ApplyFilters();
        await ApplyNavigationContextAsync(ct);
    }

    private void ApplyFilters()
    {
        IEnumerable<StrategyRunSummary> filtered = _allRuns;

        if (!string.Equals(SelectedModeFilter, "All", StringComparison.OrdinalIgnoreCase) &&
            Enum.TryParse<StrategyRunMode>(SelectedModeFilter, ignoreCase: true, out var mode))
        {
            filtered = filtered.Where(run => run.Mode == mode);
        }

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            var query = SearchText.Trim();
            filtered = filtered.Where(run =>
                run.RunId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                run.StrategyId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                run.StrategyName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                (run.PortfolioId?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false));
        }

        Runs.Clear();
        foreach (var run in filtered.OrderByDescending(static run => run.StartedAt))
        {
            Runs.Add(run);
        }

        if (SelectedRun is null || !Runs.Any(run => string.Equals(run.RunId, SelectedRun.RunId, StringComparison.Ordinal)))
        {
            SelectedRun = Runs.FirstOrDefault();
        }

        if (ComparisonRun is not null && !Runs.Any(run => string.Equals(run.RunId, ComparisonRun.RunId, StringComparison.Ordinal)))
        {
            ComparisonRun = null;
        }
        StatusText = Runs.Count switch
        {
            0 when _allRuns.Count == 0 => "No recorded strategy runs yet. Complete a backtest to populate this browser.",
            0 => "No strategy runs match the current filters.",
            _ when !string.IsNullOrWhiteSpace(_navigationContext?.StrategyId)
                => $"{Runs.Count} strategy run{(Runs.Count == 1 ? string.Empty : "s")} loaded for {_navigationContext!.StrategyId}.",
            _ => $"{Runs.Count} strategy run{(Runs.Count == 1 ? string.Empty : "s")} loaded."
        };

        RaiseRunPresentationChanged();
    }

    private async Task ApplyNavigationContextAsync(CancellationToken ct)
    {
        if (_navigationContext is null)
            return;

        if (!string.IsNullOrWhiteSpace(_navigationContext.PrimaryRunId))
        {
            SelectedRun = Runs.FirstOrDefault(run =>
                string.Equals(run.RunId, _navigationContext.PrimaryRunId, StringComparison.Ordinal));
        }
        else
        {
            SelectedRun ??= Runs.FirstOrDefault();
        }

        if (!string.IsNullOrWhiteSpace(_navigationContext.ComparisonRunId))
        {
            ComparisonRun = Runs.FirstOrDefault(run =>
                string.Equals(run.RunId, _navigationContext.ComparisonRunId, StringComparison.Ordinal));
        }
        else if (ComparisonRun is not null && !Runs.Any(run => string.Equals(run.RunId, ComparisonRun.RunId, StringComparison.Ordinal)))
        {
            ComparisonRun = null;
        }

        if (_navigationContext.AutoCompare && CanCompareRuns)
            await ExecuteCompareAsync(ct);
    }

    private async Task ExecuteCompareAsync(CancellationToken ct = default)
    {
        if (SelectedRun is null || ComparisonRun is null)
        {
            return;
        }

        ComparisonResult = null;
        StatusText = "Comparing runs...";

        var result = await _runService.CompareRunsAsync(
            [SelectedRun.RunId, ComparisonRun.RunId], ct);

        ComparisonResult = result;
        StatusText = result.Count >= 2
            ? $"Showing comparison for {result[0].StrategyName} vs {result[1].StrategyName}."
            : "Comparison complete.";
    }

    private void ClearComparison()
    {
        ComparisonRun = null;
        ComparisonResult = null;
        StatusText = Runs.Count > 0
            ? $"{Runs.Count} strategy run{(Runs.Count == 1 ? string.Empty : "s")} loaded."
            : StatusText;
    }

    private void ClearRunFilters()
    {
        SearchText = string.Empty;
        SelectedModeFilter = "All";
    }

    private void OpenDetail()
    {
        if (SelectedRun is not null)
        {
            _navigationService.NavigateTo("RunDetail", SelectedRun.RunId);
        }
    }

    private void OpenPortfolio()
    {
        if (SelectedRun is not null)
        {
            _navigationService.NavigateTo("RunPortfolio", SelectedRun.RunId);
        }
    }

    private void OpenLedger()
    {
        if (SelectedRun is not null)
        {
            _navigationService.NavigateTo("RunLedger", SelectedRun.RunId);
        }
    }

    internal static WorkstationTableModel<StrategyRunSummary> BuildRunsTable(ObservableCollection<StrategyRunSummary> rows)
        => new(
            rows,
            [
                new("Started", nameof(StrategyRunSummary.StartedAt), 132, "{0:g}"),
                new("Strategy", nameof(StrategyRunSummary.StrategyName), 180),
                new("Mode", nameof(StrategyRunSummary.Mode), 80),
                new("Status", nameof(StrategyRunSummary.Status), 96),
                new("Equity", nameof(StrategyRunSummary.FinalEquity), 104, "{0:C2}"),
                new("Net P&L", nameof(StrategyRunSummary.NetPnl), 104, "{0:C2}"),
                new("Fills", nameof(StrategyRunSummary.FillCount), 64),
                new("Run Id", nameof(StrategyRunSummary.RunId), 220)
            ],
            "Strategy runs table",
            "No strategy runs recorded",
            "Complete a backtest or paper session to populate this workbench.");

    private void NotifyCommandsChanged()
    {
        OpenDetailCommand.NotifyCanExecuteChanged();
        OpenPortfolioCommand.NotifyCanExecuteChanged();
        OpenLedgerCommand.NotifyCanExecuteChanged();
        (CompareRunsCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
    }

    private void RaiseRunPresentationChanged()
    {
        RaisePropertyChanged(nameof(HasActiveFilters));
        RaisePropertyChanged(nameof(IsEmptyStateVisible));
        RaisePropertyChanged(nameof(HasFilterRecoveryAction));
        RaisePropertyChanged(nameof(RunScopeText));
        RaisePropertyChanged(nameof(EmptyStateTitle));
        RaisePropertyChanged(nameof(EmptyStateDetail));
        RaiseSelectionPresentationChanged();
        RaiseComparisonPickerStateChanged();
        ClearRunFiltersCommand.NotifyCanExecuteChanged();
    }

    private void RaiseComparisonPickerStateChanged()
    {
        RaisePropertyChanged(nameof(CanChooseComparisonRun));
        RaisePropertyChanged(nameof(ComparisonGuidanceText));
        RaisePropertyChanged(nameof(ComparisonPanelDetail));
        RaisePropertyChanged(nameof(ComparisonPlaceholderText));
    }

    private void RaiseSelectionPresentationChanged()
    {
        RaisePropertyChanged(nameof(SelectionText));
        RaisePropertyChanged(nameof(SelectionDetail));
        RaisePropertyChanged(nameof(SelectionContextText));
        RaisePropertyChanged(nameof(SelectedRunPerformanceText));
        RaisePropertyChanged(nameof(SelectedRunEvidenceText));
        RaisePropertyChanged(nameof(ComparisonHeaderAText));
        RaisePropertyChanged(nameof(ComparisonHeaderBText));
    }

    private static string FormatRunCount(int count, string qualifier) =>
        $"{count} {qualifier} run{(count == 1 ? string.Empty : "s")}";
}
