using System;
using System.Globalization;
using Meridian.Contracts.Api.Quality;
using Meridian.Ui.Services;
using Meridian.Ui.Services.DataQuality;
using DesktopAuthenticationSession = Meridian.Wpf.Services.DesktopAuthenticationSession;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// ViewModel for the Advanced Analytics page. Manages quality reports, gap analysis,
/// cross-provider comparison, latency histograms, and rate-limit status.
/// All state is exposed as bindable properties or ObservableCollections for direct XAML binding.
/// </summary>
public sealed class AdvancedAnalyticsViewModel : BindableBase
{
    private readonly AdvancedAnalyticsServiceBase _analyticsService;
    private readonly DesktopAuthenticationSession? _authenticationSession;
    private GapAnalysisResult? _lastGapAnalysis;

    // ---- Symbol / date inputs ----
    private string _gapSymbol = string.Empty;
    private string _compareSymbol = string.Empty;
    private DateTime? _compareDate = DateTime.UtcNow.Date;
    private string _compareEventType = "Trade";

    // ---- Quality report state ----
    private string _overallScoreText = "--";
    private string _gradeText = "--";
    private Brush _gradeBadgeBackground = new SolidColorBrush(Color.FromArgb(40, 245, 101, 101));
    private string _completenessText = "--";

    // ---- Gap analysis state ----
    private bool _isGapAnalysisBusy;
    private bool _isGapSummaryVisible;
    private string _totalGapsText = "0";
    private string _totalGapDurationText = "--";
    private string _repairableGapsText = "0";
    private int _repairableGapCount;
    private bool _canRepairGaps;
    private bool _isRepairConfirmationVisible;

    // ---- Comparison state ----
    private bool _isComparisonBusy;
    private DataQualityProviderComparisonPresentation? _comparison;
    private CancellationTokenSource? _comparisonCts;

    // ---- Recommendations ----
    private bool _isRecommendationsVisible;

    // ---- InfoBar ----
    private bool _isStatusVisible;
    private string _statusIcon = string.Empty;
    private Brush _statusBrush = new SolidColorBrush(Color.FromRgb(72, 187, 120));
    private string _statusTitle = string.Empty;
    private string _statusMessage = string.Empty;

    // ---- Busy guard ----
    private bool _isRefreshBusy;

    public AdvancedAnalyticsViewModel(AdvancedAnalyticsServiceBase analyticsService, DesktopAuthenticationSession? authenticationSession = null)
    {
        _analyticsService = analyticsService ?? throw new ArgumentNullException(nameof(analyticsService));
        _authenticationSession = authenticationSession;

        RefreshAllCommand = new AsyncRelayCommand(() => RefreshAllAsync(), () => CanRefreshAll);
        GenerateReportCommand = new AsyncRelayCommand(() => GenerateReportAsync(), () => CanGenerateReport);
        AnalyzeGapsCommand = new AsyncRelayCommand(() => AnalyzeGapsAsync(), () => CanAnalyzeGaps);
        RequestRepairGapsCommand = new RelayCommand(RequestRepairGaps, () => CanRequestRepairGaps);
        ConfirmRepairGapsCommand = new AsyncRelayCommand(() => RepairGapsAsync(), () => CanConfirmRepairGaps);
        CancelRepairGapsCommand = new RelayCommand(CancelRepairGaps, () => IsRepairConfirmationVisible);
        CompareProvidersCommand = new AsyncRelayCommand(CompareProvidersAsync, () => CanCompareProviders);
        DismissStatusCommand = new RelayCommand(DismissStatus, () => IsStatusVisible);
    }

    // ---- Commands ----
    public IAsyncRelayCommand RefreshAllCommand { get; }
    public IAsyncRelayCommand GenerateReportCommand { get; }
    public IAsyncRelayCommand AnalyzeGapsCommand { get; }
    public IRelayCommand RequestRepairGapsCommand { get; }
    public IAsyncRelayCommand ConfirmRepairGapsCommand { get; }
    public IRelayCommand CancelRepairGapsCommand { get; }
    public IAsyncRelayCommand CompareProvidersCommand { get; }
    public IRelayCommand DismissStatusCommand { get; }

    // ---- Collections ----
    public ObservableCollection<string> AvailableSymbols { get; } = new();
    public ObservableCollection<SymbolQualityDisplayItem> SymbolQualityItems { get; } = new();
    public ObservableCollection<string> Recommendations { get; } = new();
    public ObservableCollection<GapDisplayItem> GapItems { get; } = new();
    public ObservableCollection<LatencyDisplayItem> LatencyItems { get; } = new();
    public ObservableCollection<RateLimitDisplayItem> RateLimitItems { get; } = new();

    // ---- Input properties ----
    public string GapSymbol
    {
        get => _gapSymbol;
        set => SetProperty(ref _gapSymbol, value);
    }

    public string CompareSymbol
    {
        get => _compareSymbol;
        set
        {
            if (SetProperty(ref _compareSymbol, value))
                InvalidateComparison();
        }
    }

    public DateTime? CompareDate
    {
        get => _compareDate;
        set
        {
            if (SetProperty(ref _compareDate, value))
                InvalidateComparison();
        }
    }

    public string CompareEventType
    {
        get => _compareEventType;
        set
        {
            if (SetProperty(ref _compareEventType, value))
                InvalidateComparison();
        }
    }

    private long? _comparisonEndpointRevision;

    public void ObserveComparisonService()
    {
        if (_authenticationSession is not null)
        {
            _authenticationSession.SignedOut -= OnSignedOut;
            _authenticationSession.SignedOut += OnSignedOut;
        }
        _analyticsService.ComparisonServiceChanged -= OnComparisonServiceChanged;
        _analyticsService.ComparisonServiceChanged += OnComparisonServiceChanged;
        if (_comparisonEndpointRevision is { } previous && previous != _analyticsService.ComparisonEndpointRevision)
            InvalidateComparison();
    }

    public void StopObservingComparisonService()
    {
        if (_authenticationSession is not null)
            _authenticationSession.SignedOut -= OnSignedOut;
        _analyticsService.ComparisonServiceChanged -= OnComparisonServiceChanged;
        CompareProvidersCommand.Cancel();
        InvalidateComparison();
    }

    private void OnSignedOut(object? sender, EventArgs e)
    {
        void Clear()
        {
            StopObservingComparisonService();
            CompareSymbol = string.Empty;
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            Clear();
        else
            _ = dispatcher.InvokeAsync(Clear, System.Windows.Threading.DispatcherPriority.Send);
    }

    private void OnComparisonServiceChanged(object? sender, ServiceUrlChangedEventArgs e)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            InvalidateComparison();
        else
            _ = dispatcher.InvokeAsync(InvalidateComparison);
    }

    private void InvalidateComparison()
    {
        _comparisonCts?.Cancel();
        Comparison = null;
        RaisePropertyChanged(nameof(CanCompareProviders));
        RaisePropertyChanged(nameof(CompareGuidanceText));
        CompareProvidersCommand.NotifyCanExecuteChanged();
    }

    // ---- Quality report properties ----
    public string OverallScoreText
    {
        get => _overallScoreText;
        private set => SetProperty(ref _overallScoreText, value);
    }

    public string GradeText
    {
        get => _gradeText;
        private set
        {
            if (SetProperty(ref _gradeText, value))
                GradeBadgeBackground = GetGradeBackground(value);
        }
    }

    public Brush GradeBadgeBackground
    {
        get => _gradeBadgeBackground;
        private set => SetProperty(ref _gradeBadgeBackground, value);
    }

    public string CompletenessText
    {
        get => _completenessText;
        private set => SetProperty(ref _completenessText, value);
    }

    // ---- Gap analysis properties ----
    public bool IsGapAnalysisBusy
    {
        get => _isGapAnalysisBusy;
        private set
        {
            if (SetProperty(ref _isGapAnalysisBusy, value))
            {
                RaisePropertyChanged(nameof(CanAnalyzeGaps));
                RaisePropertyChanged(nameof(CanRequestRepairGaps));
                RaisePropertyChanged(nameof(CanConfirmRepairGaps));
                AnalyzeGapsCommand.NotifyCanExecuteChanged();
                RequestRepairGapsCommand.NotifyCanExecuteChanged();
                ConfirmRepairGapsCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsGapSummaryVisible
    {
        get => _isGapSummaryVisible;
        private set => SetProperty(ref _isGapSummaryVisible, value);
    }

    public string TotalGapsText
    {
        get => _totalGapsText;
        private set => SetProperty(ref _totalGapsText, value);
    }

    public string TotalGapDurationText
    {
        get => _totalGapDurationText;
        private set => SetProperty(ref _totalGapDurationText, value);
    }

    public string RepairableGapsText
    {
        get => _repairableGapsText;
        private set
        {
            if (SetProperty(ref _repairableGapsText, value))
            {
                RaisePropertyChanged(nameof(RepairConfirmationDetail));
            }
        }
    }

    public bool CanRepairGaps
    {
        get => _canRepairGaps;
        private set
        {
            if (SetProperty(ref _canRepairGaps, value))
            {
                if (!value)
                {
                    IsRepairConfirmationVisible = false;
                }

                RaisePropertyChanged(nameof(CanRequestRepairGaps));
                RaisePropertyChanged(nameof(CanConfirmRepairGaps));
                RaisePropertyChanged(nameof(RepairConfirmationDetail));
                RequestRepairGapsCommand.NotifyCanExecuteChanged();
                ConfirmRepairGapsCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsRepairConfirmationVisible
    {
        get => _isRepairConfirmationVisible;
        private set
        {
            if (SetProperty(ref _isRepairConfirmationVisible, value))
            {
                RaisePropertyChanged(nameof(CanConfirmRepairGaps));
                CancelRepairGapsCommand.NotifyCanExecuteChanged();
                ConfirmRepairGapsCommand.NotifyCanExecuteChanged();
            }
        }
    }

    // ---- Comparison properties ----
    public bool IsComparisonBusy
    {
        get => _isComparisonBusy;
        private set
        {
            if (SetProperty(ref _isComparisonBusy, value))
            {
                RaisePropertyChanged(nameof(CanCompareProviders));
                RaisePropertyChanged(nameof(CompareGuidanceText));
                CompareProvidersCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsComparisonResultsVisible => Comparison is not null;

    public DataQualityProviderComparisonPresentation? Comparison
    {
        get => _comparison;
        private set
        {
            if (SetProperty(ref _comparison, value))
                RaisePropertyChanged(nameof(IsComparisonResultsVisible));
        }
    }

    // ---- Recommendations visibility ----
    public bool IsRecommendationsVisible
    {
        get => _isRecommendationsVisible;
        private set => SetProperty(ref _isRecommendationsVisible, value);
    }

    // ---- Refresh busy ----
    public bool IsRefreshBusy
    {
        get => _isRefreshBusy;
        private set
        {
            if (SetProperty(ref _isRefreshBusy, value))
            {
                RaisePropertyChanged(nameof(CanRefreshAll));
                RaisePropertyChanged(nameof(CanGenerateReport));
                RefreshAllCommand.NotifyCanExecuteChanged();
                GenerateReportCommand.NotifyCanExecuteChanged();
            }
        }
    }

    // ---- InfoBar properties ----
    public bool IsStatusVisible
    {
        get => _isStatusVisible;
        private set
        {
            if (SetProperty(ref _isStatusVisible, value))
            {
                DismissStatusCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string StatusIcon
    {
        get => _statusIcon;
        private set => SetProperty(ref _statusIcon, value);
    }

    public Brush StatusBrush
    {
        get => _statusBrush;
        private set => SetProperty(ref _statusBrush, value);
    }

    public string StatusTitle
    {
        get => _statusTitle;
        private set => SetProperty(ref _statusTitle, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public bool CanRefreshAll => !IsRefreshBusy;

    public bool CanGenerateReport => !IsRefreshBusy;

    public bool CanAnalyzeGaps => !IsGapAnalysisBusy;

    public bool CanRequestRepairGaps => CanRepairGaps && !IsGapAnalysisBusy;

    public bool CanConfirmRepairGaps => CanRequestRepairGaps && IsRepairConfirmationVisible;

    public bool CanCompareProviders => !IsComparisonBusy && !string.IsNullOrWhiteSpace(CompareSymbol)
        && CompareDate is not null && CompareEventType is "Trade" or "Quote";

    public string CompareGuidanceText
    {
        get
        {
            if (IsComparisonBusy)
                return "Provider comparison is running.";

            if (string.IsNullOrWhiteSpace(CompareSymbol))
                return "Enter a symbol to compare retained streaming observations.";
            if (CompareDate is null)
                return "Choose a UTC date.";
            if (CompareEventType is not ("Trade" or "Quote"))
                return "Choose Trade or Quote observations.";

            return string.Create(CultureInfo.InvariantCulture,
                $"{CompareSymbol.Trim().ToUpperInvariant()} · {CompareEventType} · {CompareDate:yyyy-MM-dd} UTC · All recorded providers");
        }
    }

    public string RepairConfirmationTitle => "Confirm bar backfill";

    public string RepairConfirmationDetail
    {
        get
        {
            if (!CanRepairGaps)
                return "Run gap analysis first; no repairable gaps are currently selected.";

            var scope = string.IsNullOrWhiteSpace(GapSymbol)
                ? "all analyzed symbols"
                : GapSymbol.Trim().ToUpperInvariant();

            var repairableLabel = _repairableGapCount == 1
                ? "1 bar gap"
                : $"{RepairableGapsText} bar gaps";

            return $"This backfills daily price bars for {repairableLabel} in {scope}. " +
                "It does not recover missing trades or quotes, so trade and quote gaps stay open.";
        }
    }

    // ---- Init ----

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await LoadSymbolsAsync(ct);
        await RefreshAllAsync(ct);
    }

    // ---- Refresh ----

    public async Task RefreshAllAsync(CancellationToken ct = default)
    {
        IsRefreshBusy = true;
        try
        {
            await LoadQualityReportAsync(ct);
            await LoadLatencyDataAsync(ct);
            await LoadRateLimitsAsync(ct);
        }
        finally
        {
            IsRefreshBusy = false;
        }
    }

    public async Task GenerateReportAsync(CancellationToken ct = default)
    {
        await LoadQualityReportAsync(ct);
        ShowSuccess("Quality report generated.");
    }

    // ---- Symbols ----

    public async Task LoadSymbolsAsync(CancellationToken ct = default)
    {
        try
        {
            var result = await _analyticsService.GetAllSymbolsAsync(ct);
            AvailableSymbols.Clear();
            AvailableSymbols.Add(string.Empty); // represents "All Symbols" entry
            if (result.Success)
            {
                foreach (var s in result.Symbols.Take(50))
                {
                    AvailableSymbols.Add(s.Symbol);
                }
            }
        }
        catch (Exception ex)
        {
            // Keep defaults
            global::Meridian.Wpf.Services.LoggingService.Instance.LogDebug(
                "Loading available symbols failed; keeping defaults.",
                ("exception", ex.GetType().Name),
                ("message", ex.Message));
        }
    }

    // ---- Quality report ----

    public async Task LoadQualityReportAsync(CancellationToken ct = default)
    {
        try
        {
            var result = await _analyticsService.GetQualityReportAsync(new DataQualityReportOptions
            {
                IncludeDetails = true
            }, ct);

            if (result.Success)
            {
                OverallScoreText = $"{result.OverallScore:F0}%";
                GradeText = result.Grade;

                if (result.Metrics != null)
                {
                    CompletenessText = $"{result.Metrics.CompletenessScore:F0}%";
                }

                SymbolQualityItems.Clear();
                foreach (var r in result.SymbolReports)
                {
                    SymbolQualityItems.Add(new SymbolQualityDisplayItem
                    {
                        Symbol = r.Symbol,
                        Grade = r.Grade,
                        GradeBackground = GetGradeBackground(r.Grade),
                        OverallScore = r.OverallScore,
                        CompletenessText = $"{r.CompletenessScore:F0}%",
                        IntegrityText = $"{r.IntegrityScore:F0}%",
                        IssueCount = r.Issues.Count > 0 ? r.Issues.Count.ToString() : "-"
                    });
                }

                Recommendations.Clear();
                IsRecommendationsVisible = result.Recommendations.Count > 0;
                if (IsRecommendationsVisible)
                {
                    foreach (var rec in result.Recommendations)
                    {
                        Recommendations.Add(rec);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            ShowError("Failed to load quality report", ex.Message);
        }
    }

    // ---- Gap analysis ----

    public async Task AnalyzeGapsAsync(CancellationToken ct = default)
    {
        IsGapAnalysisBusy = true;
        try
        {
            var symbol = string.IsNullOrEmpty(GapSymbol) ? null : GapSymbol;

            var result = await _analyticsService.AnalyzeGapsAsync(new GapAnalysisOptions
            {
                Symbol = symbol
            }, ct);

            _lastGapAnalysis = result;

            if (result.Success && !result.MonitoringAvailable)
            {
                // No monitoring data is not the same as no gaps: never show an empty summary here.
                ClearGapResults();
                ShowError("Gap analysis unavailable", result.Message ?? "Data-quality monitoring is not available on the server.");
            }
            else if (result.Success)
            {
                IsGapSummaryVisible = true;
                TotalGapsText = result.TotalGaps.ToString();
                TotalGapDurationText = FormatDuration(result.TotalGapDuration);

                var repairableCount = result.Gaps.Count(IsBarBackfillRepairable);
                _repairableGapCount = repairableCount;
                RepairableGapsText = repairableCount.ToString();
                CanRepairGaps = repairableCount > 0;
                IsRepairConfirmationVisible = false;

                GapItems.Clear();
                foreach (var g in result.Gaps)
                {
                    GapItems.Add(new GapDisplayItem
                    {
                        Symbol = g.Symbol,
                        EventType = g.EventType,
                        TimeRange = FormatHelpers.FormatDisplayTimeRange(g.GapStart, g.GapEnd),
                        DurationText = FormatDuration(g.Duration),
                        RepairableText = IsBarBackfillRepairable(g) ? "Bar backfill" : "Not repairable here",
                        RepairableBackground = new SolidColorBrush(IsBarBackfillRepairable(g)
                            ? Color.FromArgb(40, 72, 187, 120)
                            : Color.FromArgb(40, 160, 160, 160))
                    });
                }
            }
            else
            {
                ShowError("Gap analysis failed", result.Error ?? "Unknown error");
            }
        }
        catch (Exception ex)
        {
            ShowError("Gap analysis failed", ex.Message);
        }
        finally
        {
            IsGapAnalysisBusy = false;
        }
    }

    private void ClearGapResults()
    {
        IsGapSummaryVisible = false;
        TotalGapsText = "0";
        TotalGapDurationText = "--";
        _repairableGapCount = 0;
        RepairableGapsText = "0";
        CanRepairGaps = false;
        IsRepairConfirmationVisible = false;
        GapItems.Clear();
    }

    /// <summary>
    /// The repair action backfills historical price bars only, so it can repair bar gaps but
    /// never missing trades or quotes. Those are shown as not repairable here. The server marks
    /// bar gaps; the event type is checked again so a mislabelled row can never enable repair.
    /// </summary>
    internal static bool IsBarBackfillRepairable(AnalyticsGapRow gap) =>
        gap.IsBarBackfillRepairable && AnalyticsGapRepairScope.IsBarEventType(gap.EventType);

    public async Task RepairGapsAsync(CancellationToken ct = default)
    {
        if (_lastGapAnalysis == null || !CanRepairGaps)
        {
            ShowError("Repair unavailable", "Run gap analysis and select repairable gaps before starting a repair.");
            return;
        }

        try
        {
            IsRepairConfirmationVisible = false;
            var repairable = _lastGapAnalysis.Gaps.Where(IsBarBackfillRepairable).ToList();
            var result = await _analyticsService.RepairGapsAsync(new GapRepairOptions
            {
                Symbols = repairable.Select(g => g.Symbol).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                From = DateOnly.FromDateTime(repairable.Min(g => g.GapStart).UtcDateTime),
                To = DateOnly.FromDateTime(repairable.Max(g => g.GapEnd).UtcDateTime),
                UseAlternativeProviders = true
            }, ct);

            if (result.Success)
            {
                ShowSuccess($"Bar backfill finished: daily bars written for {result.GapsRepaired} of {result.GapsAttempted} symbols ({result.RecordsRecovered} bars). Trade and quote gaps are not refilled by this action.");
                await AnalyzeGapsAsync(ct);
            }
            else
            {
                ShowError("Repair failed", result.Error ?? "Unknown error");
            }
        }
        catch (Exception ex)
        {
            ShowError("Repair failed", ex.Message);
        }
    }

    // ---- Cross-provider comparison ----

    public async Task CompareProvidersAsync(CancellationToken ct = default)
    {
        if (!CanCompareProviders || CompareDate is not { } date || ct.IsCancellationRequested)
            return;

        var symbol = CompareSymbol.Trim().ToUpperInvariant();
        _comparisonEndpointRevision = _analyticsService.ComparisonEndpointRevision;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _comparisonCts = request;
        Comparison = null;
        IsComparisonBusy = true;
        try
        {
            var result = await _analyticsService.CompareProvidersAsync(new CrossProviderComparisonOptions
            {
                Symbol = symbol,
                Date = DateOnly.FromDateTime(date),
                EventType = CompareEventType
            }, request.Token);

            // Some transports return an unavailable result on cancellation. Never show it for a new scope.
            if (request.IsCancellationRequested)
                return;
            if (result.Error is { } error)
                ShowError("Comparison unavailable", error);
            else
                Comparison = DataQualityPresentationService.BuildSourceAgreement(symbol, result.Agreement, DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // The user changed scope or left the page.
        }
        catch (Exception ex)
        {
            if (!request.IsCancellationRequested)
            {
                Comparison = DataQualityPresentationService.BuildSourceAgreement(symbol, null, DateTimeOffset.UtcNow);
                ShowError("Comparison unavailable", ex.Message);
            }
        }
        finally
        {
            _comparisonCts = null;
            IsComparisonBusy = false;
        }
    }

    // ---- Latency ----

    public async Task LoadLatencyDataAsync(CancellationToken ct = default)
    {
        try
        {
            var result = await _analyticsService.GetLatencyHistogramAsync(ct: ct);

            LatencyItems.Clear();
            if (result.Success)
            {
                var maxP99 = result.Providers.Count > 0 ? result.Providers.Max(p => p.P99Ms) : 100;
                if (maxP99 < 1)
                    maxP99 = 100;

                foreach (var p in result.Providers)
                {
                    LatencyItems.Add(new LatencyDisplayItem
                    {
                        Provider = p.Provider,
                        P50Text = $"{p.P50Ms:F0}ms",
                        P95Text = $"{p.P95Ms:F0}ms",
                        P99Text = $"{p.P99Ms:F0}ms",
                        LatencyPercent = (p.P50Ms / maxP99) * 100
                    });
                }
            }
            else
            {
                SetDefaultLatencyItems();
            }
        }
        catch
        {
            SetDefaultLatencyItems();
        }
    }

    private void SetDefaultLatencyItems()
    {
        LatencyItems.Clear();
        LatencyItems.Add(new LatencyDisplayItem { Provider = "Alpaca", P50Text = "--ms", P95Text = "--ms", P99Text = "--ms" });
        LatencyItems.Add(new LatencyDisplayItem { Provider = "Polygon", P50Text = "--ms", P95Text = "--ms", P99Text = "--ms" });
    }

    // ---- Rate limits ----

    public async Task LoadRateLimitsAsync(CancellationToken ct = default)
    {
        try
        {
            var result = await _analyticsService.GetRateLimitStatusAsync(ct);

            RateLimitItems.Clear();
            if (result.Success)
            {
                foreach (var p in result.Providers)
                {
                    RateLimitItems.Add(new RateLimitDisplayItem
                    {
                        Provider = p.Provider,
                        UsagePercent = p.UsagePercent,
                        UsageText = $"{p.RequestsUsed}/{p.RequestsPerMinute}",
                        StatusText = p.IsThrottled ? "Throttled" : (p.UsagePercent > 80 ? "High" : "OK"),
                        UsageColor = new SolidColorBrush(p.IsThrottled
                            ? Color.FromRgb(245, 101, 101)
                            : (p.UsagePercent > 80 ? Color.FromRgb(237, 137, 54) : Color.FromRgb(72, 187, 120))),
                        StatusBackground = new SolidColorBrush(p.IsThrottled
                            ? Color.FromArgb(40, 245, 101, 101)
                            : (p.UsagePercent > 80 ? Color.FromArgb(40, 237, 137, 54) : Color.FromArgb(40, 72, 187, 120)))
                    });
                }
            }
            else
            {
                SetDefaultRateLimitItems();
            }
        }
        catch
        {
            SetDefaultRateLimitItems();
        }
    }

    private void SetDefaultRateLimitItems()
    {
        RateLimitItems.Clear();
        RateLimitItems.Add(new RateLimitDisplayItem { Provider = "Alpaca", UsageText = "--/--", StatusText = "--", UsagePercent = 0 });
        RateLimitItems.Add(new RateLimitDisplayItem { Provider = "Polygon", UsageText = "--/--", StatusText = "--", UsagePercent = 0 });
    }

    // ---- Helpers ----

    public void DismissStatus() => IsStatusVisible = false;

    public void RequestRepairGaps()
    {
        if (!CanRequestRepairGaps)
            return;

        IsRepairConfirmationVisible = true;
    }

    public void CancelRepairGaps() => IsRepairConfirmationVisible = false;

    public void ShowSuccess(string message) =>
        SetStatus("\uE73E", Color.FromRgb(72, 187, 120), "Success", message);

    private void ShowError(string title, string message) =>
        SetStatus("\uEA39", Color.FromRgb(245, 101, 101), title, message);

    private void SetStatus(string icon, Color color, string title, string message)
    {
        StatusIcon = icon;
        StatusBrush = new SolidColorBrush(color);
        StatusTitle = title;
        StatusMessage = message;
        IsStatusVisible = true;
    }

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalDays >= 1)
            return $"{(int)duration.TotalDays}d {duration.Hours}h";
        if (duration.TotalHours >= 1)
            return $"{(int)duration.TotalHours}h {duration.Minutes}m";
        return $"{(int)duration.TotalMinutes}m";
    }

    private static SolidColorBrush GetGradeBackground(string grade) => grade switch
    {
        "A" or "A+" => new SolidColorBrush(Color.FromArgb(40, 72, 187, 120)),
        "B" or "B+" => new SolidColorBrush(Color.FromArgb(40, 88, 166, 255)),
        "C" or "C+" => new SolidColorBrush(Color.FromArgb(40, 237, 137, 54)),
        _ => new SolidColorBrush(Color.FromArgb(40, 245, 101, 101))
    };
}

// ---- Display item types ----

/// <summary>
/// Presents a symbol's quality grade, completeness, integrity, and issue count.
/// </summary>
public sealed class SymbolQualityDisplayItem
{
    public string Symbol { get; set; } = string.Empty;
    public string Grade { get; set; } = string.Empty;
    public SolidColorBrush? GradeBackground { get; set; }
    public double OverallScore { get; set; }
    public string CompletenessText { get; set; } = string.Empty;
    public string IntegrityText { get; set; } = string.Empty;
    public string IssueCount { get; set; } = string.Empty;
}

/// <summary>
/// Presents a market-data gap's symbol, event type, interval, and repairability.
/// </summary>
public sealed class GapDisplayItem
{
    public string Symbol { get; set; } = string.Empty;
    public string EventType { get; set; } = string.Empty;
    public string TimeRange { get; set; } = string.Empty;
    public string DurationText { get; set; } = string.Empty;
    public string RepairableText { get; set; } = string.Empty;
    public SolidColorBrush? RepairableBackground { get; set; }
}

/// <summary>
/// Presents provider latency percentiles and a normalized latency display value.
/// </summary>
public sealed class LatencyDisplayItem
{
    public string Provider { get; set; } = string.Empty;
    public string P50Text { get; set; } = string.Empty;
    public string P95Text { get; set; } = string.Empty;
    public string P99Text { get; set; } = string.Empty;
    public double LatencyPercent { get; set; }
}

/// <summary>
/// Presents provider quota usage and its visual status.
/// </summary>
public sealed class RateLimitDisplayItem
{
    public string Provider { get; set; } = string.Empty;
    public double UsagePercent { get; set; }
    public string UsageText { get; set; } = string.Empty;
    public string StatusText { get; set; } = string.Empty;
    public SolidColorBrush? UsageColor { get; set; }
    public SolidColorBrush? StatusBackground { get; set; }
}
