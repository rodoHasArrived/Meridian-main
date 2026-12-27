using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Services;
using Meridian.Wpf.Models;
using Meridian.Wpf.Services;
using Meridian.Wpf.Workstation.Models;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// Polls the authorized positions and cost summary together every five seconds.
/// Calculation time is independent of mark readiness.
/// </summary>
public sealed class AggregatePortfolioViewModel : BindableBase, IDisposable
{
    private readonly ApiClientService _apiClient;
    private readonly DesktopAuthenticationSession? _authenticationSession;
    private readonly DispatcherTimer _refreshTimer;
    private readonly CancellationTokenSource _cts = new();
    private long? _snapshotRevision;
    private bool _isDisposed;
    private AggregatedPositionRow? _selectedPosition;
    private InspectorPanelModel _selectedPositionInspector = BuildEmptyPositionInspector();

    // ── Exposure summary ──────────────────────────────────────────────────────

    private AggregatePortfolioExposurePresentation _exposure = new();
    public AggregatePortfolioExposurePresentation Exposure
    {
        get => _exposure;
        private set => SetProperty(ref _exposure, value);
    }

    private string _statusText = "Loading…";
    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    private bool _isRefreshing;
    public bool IsRefreshing
    {
        get => _isRefreshing;
        private set
        {
            if (SetProperty(ref _isRefreshing, value))
            {
                OnPropertyChanged(nameof(CanRefreshPortfolio));
                RefreshCommand.NotifyCanExecuteChanged();
                UpdatePositionsPresentation();
            }
        }
    }

    private string _positionsEmptyStateTitle = "Waiting for aggregate portfolio";
    public string PositionsEmptyStateTitle
    {
        get => _positionsEmptyStateTitle;
        private set => SetProperty(ref _positionsEmptyStateTitle, value);
    }

    private string _positionsEmptyStateDetail = "Meridian will load cross-strategy exposure and netted positions from the local workstation service.";
    public string PositionsEmptyStateDetail
    {
        get => _positionsEmptyStateDetail;
        private set => SetProperty(ref _positionsEmptyStateDetail, value);
    }

    // ── Netted positions grid ─────────────────────────────────────────────────

    public ObservableCollection<AggregatedPositionRow> Positions { get; } = [];

    public WorkstationTableModel<AggregatedPositionRow> PositionsTable { get; }

    public AggregatedPositionRow? SelectedPosition
    {
        get => _selectedPosition;
        set
        {
            if (SetProperty(ref _selectedPosition, value))
            {
                SelectedPositionInspector = value is null
                    ? BuildEmptyPositionInspector()
                    : BuildPositionInspector(value);
                RaiseSelectedPositionStateChanged();
            }
        }
    }

    public InspectorPanelModel SelectedPositionInspector
    {
        get => _selectedPositionInspector;
        private set => SetProperty(ref _selectedPositionInspector, value);
    }

    private bool _hasLoadedPortfolioSnapshot;
    private bool _hasLoadError;

    public bool HasPositions => Positions.Count > 0;

    public bool IsPositionsGridVisible => HasPositions;

    public bool IsPositionsEmptyStateVisible => !HasPositions;

    public bool HasSelectedPosition => SelectedPosition is not null;

    public bool CanRefreshPortfolio => !_isDisposed && !IsRefreshing;

    public bool CanOpenSelectedSecurity => !string.IsNullOrWhiteSpace(SelectedPosition?.Symbol);

    public string SelectedSecurityTooltip => SelectedPosition switch
    {
        null => "Select a netted position before opening Security Master.",
        { Symbol: { Length: > 0 } symbol } => $"Open Security Master lookup for {symbol}.",
        _ => "Select a symbol-linked netted position before opening Security Master."
    };

    public string PortfolioActionStateTitle => HasPositions
        ? IsRefreshing ? "Refreshing · previous read shown" : "Aggregate positions loaded"
        : PositionsEmptyStateTitle;

    public string PortfolioActionStateDetail => HasPositions
        ? SelectedSecurityTooltip
        : PositionsEmptyStateDetail;

    // ── Commands ──────────────────────────────────────────────────────────────

    /// <summary>Losses these holdings would have had on past market days. Runs only when asked.</summary>
    public HoldingsLossStudyViewModel LossStudy { get; }

    /// <summary>What these holdings would gain or lose if conditions changed. Runs only when asked.</summary>
    public HoldingsScenarioViewModel Scenario { get; }

    /// <summary>What these holdings would do if a past period happened again. Runs only when asked.</summary>
    public HoldingsPeriodReplayViewModel PeriodReplay { get; }

    /// <summary>The account every study is about, or null for the whole book.</summary>
    public string? StudyAccountId
    {
        get => LossStudy.FundAccountId;
        set => LossStudy.FundAccountId = Scenario.FundAccountId = PeriodReplay.FundAccountId = value;
    }

    public IAsyncRelayCommand RefreshCommand { get; }
    public IRelayCommand OpenSelectedSecurityCommand { get; }

    // ── Constructor ───────────────────────────────────────────────────────────

    public AggregatePortfolioViewModel(ApiClientService apiClient, DesktopAuthenticationSession? authenticationSession = null)
    {
        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
        _authenticationSession = authenticationSession;
        LossStudy = new HoldingsLossStudyViewModel(_apiClient);
        Scenario = new HoldingsScenarioViewModel(_apiClient);
        PeriodReplay = new HoldingsPeriodReplayViewModel(_apiClient);

        PositionsTable = new WorkstationTableModel<AggregatedPositionRow>(
            Positions,
            [
                new("Symbol", nameof(AggregatedPositionRow.Symbol), 90),
                new("Net qty", nameof(AggregatedPositionRow.TotalQuantity), 105, "{0:#,0.############################}"),
                new("Long qty", nameof(AggregatedPositionRow.LongQuantity), 105, "{0:#,0.############################}"),
                new("Short qty", nameof(AggregatedPositionRow.ShortQuantity), 105, "{0:#,0.############################}"),
                new("Run IDs", nameof(AggregatedPositionRow.ContributingRunsText), 75),
                new("Avg. cost / unit", nameof(AggregatedPositionRow.AverageCostText), 160),
                new("Mark readiness", "Mark.Label", 125),
                new("Observed on", "Mark.ObservedOn", 110),
                new("Mark age", "Mark.Age", 90),
                new("Recorded unrealized P&L", nameof(AggregatedPositionRow.RecordedPnlText), 230)
            ],
            "Netted positions",
            "No netted positions",
            "Refresh aggregate portfolio data before reviewing cross-strategy exposure.");

        RefreshCommand = new AsyncRelayCommand(() => RefreshAsync(), () => CanRefreshPortfolio);
        OpenSelectedSecurityCommand = new RelayCommand(OpenSelectedSecurity, () => CanOpenSelectedSecurity);

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _refreshTimer.Tick += (_, _) =>
        {
            if (CanRefreshPortfolio)
                _ = RefreshCommand.ExecuteAsync(null);
        };

        _apiClient.ServiceUrlChanged += OnServiceUrlChanged;
        if (_authenticationSession is not null)
            _authenticationSession.SignedOut += OnSignedOut;
        UpdatePositionsPresentation();
    }

    // ── Lifecycle ─────────────────────────────────────────────────────────────

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await RefreshAsync(ct);
        if (!_isDisposed && !ct.IsCancellationRequested)
            _refreshTimer.Start();
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        LossStudy.Dispose();
        Scenario.Dispose();
        PeriodReplay.Dispose();
        _apiClient.ServiceUrlChanged -= OnServiceUrlChanged;
        if (_authenticationSession is not null)
            _authenticationSession.SignedOut -= OnSignedOut;
        _refreshTimer.Stop();

        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Page unload and DI container disposal can race during navigation tests.
        }

        _cts.Dispose();
    }

    // ── Data loading ──────────────────────────────────────────────────────────

    // The shell can remain loaded behind the login dialog. Retire this page's poll
    // before a different operator gets a cookie for the same service.
    private void OnSignedOut(object? sender, EventArgs e)
    {
        void Retire()
        {
            if (_isDisposed)
                return;
            Dispose();
            ApplySnapshot(AggregatePortfolioExposurePresentation.Unavailable("Signed out. Reopen the portfolio after sign-in."));
            UpdatePositionsPresentation();
            OnPropertyChanged(nameof(CanRefreshPortfolio));
            RefreshCommand.NotifyCanExecuteChanged();
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            Retire();
        else
            _ = dispatcher.InvokeAsync(Retire, DispatcherPriority.Send);
    }

    private void OnServiceUrlChanged(object? sender, ServiceUrlChangedEventArgs e)
    {
        void Invalidate()
        {
            if (_isDisposed)
                return;
            _snapshotRevision = null;
            ApplySnapshot(AggregatePortfolioExposurePresentation.Unavailable("Service changed. Refresh the portfolio."));
            UpdatePositionsPresentation();
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            dispatcher.Invoke(Invalidate);
        else
            Invalidate();
    }

    private async Task RefreshAsync(CancellationToken ct = default)
    {
        if (!CanRefreshPortfolio || ct.IsCancellationRequested)
            return;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, ct);
        IsRefreshing = true;
        try
        {
            var revision = _apiClient.Configuration.Revision;
            if (_snapshotRevision is { } previous && previous != revision)
                ApplySnapshot(AggregatePortfolioExposurePresentation.Unavailable("Service changed. Refreshing portfolio."));

            var snapshot = await AggregatePortfolioExposurePresentation.LoadAsync(_apiClient, linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            if (!_isDisposed)
            {
                _snapshotRevision = revision;
                ApplySnapshot(revision == _apiClient.Configuration.Revision
                    ? snapshot
                    : AggregatePortfolioExposurePresentation.Unavailable("Service changed. Refresh the portfolio."));
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            if (!_isDisposed)
                ApplySnapshot(AggregatePortfolioExposurePresentation.Unavailable("Refresh canceled. Refresh to read positions."));
        }
        catch (Exception ex)
        {
            Meridian.Ui.Services.LoggingService.Instance.LogWarning(
                "Aggregate portfolio refresh failed with {Failure}.", null, ("Failure", ex.GetType().Name));
            if (!_isDisposed)
                ApplySnapshot(AggregatePortfolioExposurePresentation.Unavailable("Portfolio unavailable. Check the workstation service and refresh."));
        }
        finally
        {
            IsRefreshing = false;
        }
    }

    private void ApplySnapshot(AggregatePortfolioExposurePresentation snapshot)
    {
        var selectedSymbol = SelectedPosition?.Symbol;
        var rows = snapshot.Positions ?? [];
        Exposure = snapshot;
        _hasLoadError = snapshot.Positions is null;
        StatusText = _hasLoadError ? "Aggregate portfolio unavailable." : $"Netted symbols in scope · {rows.Count}";

        // Keep unchanged row objects in place. A changed or reordered row retains selection
        // by symbol, while a removed symbol must not redirect an action to another security.
        for (var index = 0; index < rows.Count; index++)
        {
            var p = rows[index];
            var row = new AggregatedPositionRow(
                p.Symbol, p.TotalQuantity, p.LongQuantity, p.ShortQuantity,
                p.WeightedAverageCost, p.TotalUnrealisedPnl, p.ContributingRuns,
                p.MarkFreshness, snapshot.CostCurrency);
            if (index >= Positions.Count)
                Positions.Add(row);
            else if (Positions[index] != row)
                Positions[index] = row;
        }
        while (Positions.Count > rows.Count)
            Positions.RemoveAt(Positions.Count - 1);

        SelectedPosition = !_hasLoadedPortfolioSnapshot
            ? Positions.FirstOrDefault()
            : Positions.FirstOrDefault(p => string.Equals(p.Symbol, selectedSymbol, StringComparison.OrdinalIgnoreCase));
        _hasLoadedPortfolioSnapshot |= snapshot.Positions is not null;
    }

    public static AggregatePortfolioEmptyState BuildPositionsEmptyState(
        bool isRefreshing,
        bool hasLoadedPortfolioSnapshot,
        bool hasLoadError,
        int positionCount)
    {
        if (positionCount > 0)
        {
            return new AggregatePortfolioEmptyState(
                IsVisible: false,
                Title: string.Empty,
                Detail: string.Empty);
        }

        if (isRefreshing)
        {
            return new AggregatePortfolioEmptyState(
                IsVisible: true,
                Title: "Loading aggregate portfolio",
                Detail: "Waiting for the local workstation service to return cross-strategy exposure and netted position rows.");
        }

        if (hasLoadError)
        {
            return new AggregatePortfolioEmptyState(
                IsVisible: true,
                Title: "Aggregate portfolio unavailable",
                Detail: "Refresh after the local workstation service is reachable and portfolio aggregation endpoints are responding.");
        }

        if (!hasLoadedPortfolioSnapshot)
        {
            return new AggregatePortfolioEmptyState(
                IsVisible: true,
                Title: "Waiting for aggregate portfolio",
                Detail: "Meridian will load cross-strategy exposure and netted positions from the local workstation service.");
        }

        return new AggregatePortfolioEmptyState(
            IsVisible: true,
            Title: "No netted positions yet",
            Detail: "No cross-strategy position rows are visible. Check active strategy runs and account access.");
    }

    private void UpdatePositionsPresentation()
    {
        var state = BuildPositionsEmptyState(
            IsRefreshing,
            _hasLoadedPortfolioSnapshot,
            _hasLoadError,
            Positions.Count);

        PositionsEmptyStateTitle = state.Title;
        PositionsEmptyStateDetail = _hasLoadError && !IsRefreshing ? Exposure.CoverageText : state.Detail;
        OnPropertyChanged(nameof(HasPositions));
        OnPropertyChanged(nameof(IsPositionsGridVisible));
        OnPropertyChanged(nameof(IsPositionsEmptyStateVisible));
        OnPropertyChanged(nameof(PortfolioActionStateTitle));
        OnPropertyChanged(nameof(PortfolioActionStateDetail));
    }

    private void RaiseSelectedPositionStateChanged()
    {
        OnPropertyChanged(nameof(HasSelectedPosition));
        OnPropertyChanged(nameof(CanOpenSelectedSecurity));
        OnPropertyChanged(nameof(SelectedSecurityTooltip));
        OnPropertyChanged(nameof(PortfolioActionStateDetail));
        OpenSelectedSecurityCommand.NotifyCanExecuteChanged();
    }

    internal static InspectorPanelModel BuildPositionInspector(AggregatedPositionRow selected)
        => new()
        {
            Title = selected.Symbol,
            Subtitle = "Cross-strategy netted position",
            Detail = selected.Mark.Reason,
            Badge = new WorkstationBadgeModel(
                "Mark readiness",
                selected.Mark.Label,
                "\uE8A5",
                selected.Mark.Tone),
            Facts =
            [
                new("Net quantity", AggregatedPositionRow.Format(selected.TotalQuantity)),
                new("Long quantity", AggregatedPositionRow.Format(selected.LongQuantity)),
                new("Short quantity", AggregatedPositionRow.Format(selected.ShortQuantity)),
                new("Weighted average cost / unit", selected.AverageCostText),
                new("Recorded unrealized P&L", selected.RecordedPnlText),
                new("Mark observed on", selected.Mark.ObservedOn),
                new("Mark age", selected.Mark.Age),
                new("Valuation date", selected.Mark.ValuationDate),
                new("Mark policy", selected.Mark.PolicyVersion),
                new("Distinct run IDs", selected.ContributingRunsText),
                new("Source", "Aggregate portfolio")
            ]
        };

    private static InspectorPanelModel BuildEmptyPositionInspector()
        => new()
        {
            Title = "No netted position selected",
            Subtitle = "Aggregate portfolio inspector",
            Detail = "Select a netted position row to inspect cross-strategy exposure and unlock Security Master lookup."
        };

    private void OpenSelectedSecurity()
    {
        if (!string.IsNullOrWhiteSpace(SelectedPosition?.Symbol))
        {
            NavigationService.Instance.NavigateTo("SecurityMaster", SelectedPosition.Symbol);
        }
    }
}

/// <summary>Row model for the netted positions grid in <see cref="AggregatePortfolioViewModel"/>.</summary>
public sealed record AggregatedPositionRow(
    string Symbol,
    decimal? TotalQuantity,
    decimal? LongQuantity,
    decimal? ShortQuantity,
    decimal? WeightedAverageCost,
    decimal? TotalUnrealisedPnl,
    int? ContributingRuns,
    MarkFreshnessAssessmentDto? MarkFreshness = null,
    string? CostCurrency = null)
{
    public MarkFreshnessPresentation Mark => new(MarkFreshness);

    public string ContributingRunsText => ContributingRuns?.ToString(CultureInfo.InvariantCulture) ?? "Unknown";

    // A signed weighted cost can be negative or undefined when runs offset each other.
    public string AverageCostText => LongQuantity > 0m && ShortQuantity > 0m
        ? "Offsetting lots"
        : CostCurrency is not null && TotalQuantity is not (null or 0m) && WeightedAverageCost.HasValue
            ? $"{CostCurrency} {Format(WeightedAverageCost)}" : "Unavailable";

    // The cost currency is evidence for cost only. Never assign it to a retained P&L.
    public string RecordedPnlText => CostCurrency is not null && TotalUnrealisedPnl.HasValue
        ? $"{Format(TotalUnrealisedPnl)} · currency unknown" : "Unavailable";

    internal static string Format(decimal? value)
        => value?.ToString("#,0.############################", CultureInfo.InvariantCulture) ?? "Unavailable";
}

public sealed record AggregatePortfolioEmptyState(bool IsVisible, string Title, string Detail);
