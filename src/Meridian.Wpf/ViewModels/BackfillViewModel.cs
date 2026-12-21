using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Api;
using Meridian.Contracts.Backfill;
using Meridian.Contracts.Configuration;
using Meridian.Core.Diagnostics;
using Meridian.Ui.Services;
using Meridian.Wpf.Contracts;
using Meridian.Wpf.Models;
using Meridian.Wpf.Services;
using Meridian.Wpf.Workstation.Models;
using UiBackfillCompletedEventArgs = Meridian.Ui.Services.BackfillCompletedEventArgs;
using UiBackfillProgressEventArgs = Meridian.Ui.Services.BackfillProgressEventArgs;
using UiBackfillService = Meridian.Ui.Services.BackfillService;
using WpfServices = Meridian.Wpf.Services;

namespace Meridian.Wpf.ViewModels;

public readonly record struct BackfillStatsPresentation(
    string TotalBarsText,
    string SymbolsProcessedText,
    string RunWindowText,
    string LastSuccessfulRunText);

/// <summary>
/// ViewModel for the Backfill page.
/// All state, collections, timer management, and backfill orchestration live here;
/// the code-behind is thinned to lifecycle wiring and form-input delegation.
/// Provides contextual commands for the command palette when activated.
/// </summary>
public sealed partial class BackfillViewModel : BindableBase, IPageActivationLifetime, IDisposable, ICommandContextProvider, IPageActionBarProvider
{
    private readonly WpfServices.NotificationService _notificationService;
    private readonly WpfServices.NavigationService _navigationService;
    private readonly WpfServices.LoggingService _loggingService;
    private readonly WpfServices.ConfigService _configService;
    private readonly BackfillApiService _backfillApiService;
    private readonly UiBackfillService _backfillService;
    private readonly WpfServices.DesktopAuthenticationSession _authenticationSession;
    private readonly WpfServices.TaskbarProgressService _taskbarProgressService;
    private readonly WpfServices.ToastNotificationService _toastNotificationService;
    private readonly CommandPaletteService _commandPaletteService;

    private readonly DispatcherTimer _progressPollTimer;
    private CancellationTokenSource? _activationCts;
    private string? _displayedHostKey;
    private string? _displayedOperatorKey;
    private bool _isPolling;
    private long _historyRead;
    private long _recoveryRead;
    private long _statusRead;
    private long _progressRead;
    private bool _showLocalResult;
    private string _requestRange = "Range unavailable";
    private bool _hasLocalRequest;
    private long _localAttempt;
    internal Action? FocusDraft { private get; set; }
    internal Func<bool>? ConfirmStopWaiting { private get; set; }

    public bool HasLocalRequest
    {
        get => _hasLocalRequest;
        private set => SetProperty(ref _hasLocalRequest, value);
    }
    private bool _isActive;
    private bool _isDisposed;

    // ── Public collections ──────────────────────────────────────────────────
    public ObservableCollection<SymbolProgressInfo> SymbolProgress => WorkbenchSection.SymbolProgress;
    public ObservableCollection<ScheduledJobInfo> ScheduledJobs => WorkbenchSection.ScheduledJobs;
    public ObservableCollection<ResumableJobInfo> ResumableJobs => WorkbenchSection.ResumableJobs;
    public ObservableCollection<GapAnalysisItem> GapItems => WorkbenchSection.GapItems;
    public ObservableCollection<BackfillRemediationQueuePresentation> RemediationQueue => WorkbenchSection.RemediationQueue;
    public WorkstationTableModel<SymbolProgressInfo> SymbolProgressTable => WorkbenchSection.SymbolProgressTable;
    public WorkstationTableModel<GapAnalysisItem> GapItemsTable => WorkbenchSection.GapItemsTable;

    // ── Bindable properties ─────────────────────────────────────────────────
    public string BackfillStatusText
    {
        get => WorkbenchSection.BackfillStatusText;
        private set => SetBackfillSectionProperty(WorkbenchSection.BackfillStatusText, text => WorkbenchSection.BackfillStatusText = text, value);
    }

    public string OverallProgressText
    {
        get => WorkbenchSection.OverallProgressText;
        private set => SetBackfillSectionProperty(WorkbenchSection.OverallProgressText, text => WorkbenchSection.OverallProgressText = text, value);
    }

    public double OverallProgressPercent
    {
        get => WorkbenchSection.OverallProgressPercent;
        private set => SetBackfillSectionProperty(WorkbenchSection.OverallProgressPercent, percent => WorkbenchSection.OverallProgressPercent = percent, value);
    }

    public string PauseButtonContent
    {
        get => WorkbenchSection.PauseButtonContent;
        private set => SetBackfillSectionProperty(WorkbenchSection.PauseButtonContent, text => WorkbenchSection.PauseButtonContent = text, value);
    }

    private bool _isBackfillActive;
    private bool _lastStartSetupCanStart;
    private bool _isWaitingForOtherHost;
    public bool IsWaitingForOtherHost
    {
        get => _isWaitingForOtherHost;
        private set
        {
            if (SetProperty(ref _isWaitingForOtherHost, value))
                CanStartBackfill = _lastStartSetupCanStart && !IsBackfillActive && !value;
        }
    }

    public bool IsBackfillActive
    {
        get => _isBackfillActive;
        private set
        {
            if (SetProperty(ref _isBackfillActive, value))
                CanStartBackfill = _lastStartSetupCanStart && !value && !IsWaitingForOtherHost;
        }
    }

    public bool IsProgressVisible
    {
        get => WorkbenchSection.IsProgressVisible;
        private set => SetBackfillSectionProperty(WorkbenchSection.IsProgressVisible, visible => WorkbenchSection.IsProgressVisible = visible, value);
    }

    public bool HasProviderProgress
    {
        get => WorkbenchSection.HasProviderProgress;
        private set => SetBackfillSectionProperty(WorkbenchSection.HasProviderProgress, hasProgress => WorkbenchSection.HasProviderProgress = hasProgress, value);
    }

    public bool HasRemediationQueue
    {
        get => WorkbenchSection.HasRemediationQueue;
        private set => SetBackfillSectionProperty(WorkbenchSection.HasRemediationQueue, hasQueue => WorkbenchSection.HasRemediationQueue = hasQueue, value);
    }

    public string ProviderProgressObservedText
    {
        get => WorkbenchSection.ProviderProgressObservedText;
        private set => SetBackfillSectionProperty(WorkbenchSection.ProviderProgressObservedText, text => WorkbenchSection.ProviderProgressObservedText = text, value);
    }

    public string RemediationDefaultProviderText
    {
        get => WorkbenchSection.RemediationDefaultProviderText;
        private set => SetBackfillSectionProperty(WorkbenchSection.RemediationDefaultProviderText, text => WorkbenchSection.RemediationDefaultProviderText = text, value);
    }

    public bool HasNoScheduledJobs
    {
        get => WorkbenchSection.HasNoScheduledJobs;
        private set => SetBackfillSectionProperty(WorkbenchSection.HasNoScheduledJobs, empty => WorkbenchSection.HasNoScheduledJobs = empty, value);
    }

    public bool HasNoResumableJobs
    {
        get => WorkbenchSection.HasNoResumableJobs;
        private set => SetBackfillSectionProperty(WorkbenchSection.HasNoResumableJobs, empty => WorkbenchSection.HasNoResumableJobs = empty, value);
    }

    private string _granularityHintText = "Daily is recommended for broad symbol lists and long history windows.";
    public string GranularityHintText
    {
        get => _granularityHintText;
        private set => SetProperty(ref _granularityHintText, value);
    }

    public string GapAnalysisSummaryText
    {
        get => WorkbenchSection.GapAnalysisSummaryText;
        private set => SetBackfillSectionProperty(WorkbenchSection.GapAnalysisSummaryText, text => WorkbenchSection.GapAnalysisSummaryText = text, value);
    }

    public string GapActionHintText
    {
        get => WorkbenchSection.GapActionHintText;
        private set => SetBackfillSectionProperty(WorkbenchSection.GapActionHintText, text => WorkbenchSection.GapActionHintText = text, value);
    }

    public bool IsGapAnalysisCardVisible
    {
        get => WorkbenchSection.IsGapAnalysisCardVisible;
        private set => SetBackfillSectionProperty(WorkbenchSection.IsGapAnalysisCardVisible, visible => WorkbenchSection.IsGapAnalysisCardVisible = visible, value);
    }

    public bool IsGapListVisible
    {
        get => WorkbenchSection.IsGapListVisible;
        private set => SetBackfillSectionProperty(WorkbenchSection.IsGapListVisible, visible => WorkbenchSection.IsGapListVisible = visible, value);
    }

    public Meridian.Contracts.Api.BackfillResultDto? LastApiStatus
    {
        get => StatusSection.LastApiStatus;
        private set => SetBackfillSectionProperty(StatusSection.LastApiStatus, status => StatusSection.LastApiStatus = status, value);
    }

    public bool HasApiStatus
    {
        get => StatusSection.HasApiStatus;
        private set => SetBackfillSectionProperty(StatusSection.HasApiStatus, hasStatus => StatusSection.HasApiStatus = hasStatus, value);
    }

    public Visibility LastStatusVisibility
    {
        get => StatusSection.LastStatusVisibility;
        private set => SetBackfillSectionProperty(StatusSection.LastStatusVisibility, visibility => StatusSection.LastStatusVisibility = visibility, value);
    }

    public Visibility EmptyStatusVisibility
    {
        get => StatusSection.EmptyStatusVisibility;
        private set => SetBackfillSectionProperty(StatusSection.EmptyStatusVisibility, visibility => StatusSection.EmptyStatusVisibility = visibility, value);
    }

    public string LastRunStatusText
    {
        get => StatusSection.LastRunStatusText;
        private set => SetBackfillSectionProperty(StatusSection.LastRunStatusText, text => StatusSection.LastRunStatusText = text, value);
    }

    public Brush LastRunStatusBrush
    {
        get => StatusSection.LastRunStatusBrush;
        private set => SetBackfillSectionProperty(StatusSection.LastRunStatusBrush, brush => StatusSection.LastRunStatusBrush = brush, value);
    }

    public string LastRunProviderText
    {
        get => StatusSection.LastRunProviderText;
        private set => SetBackfillSectionProperty(StatusSection.LastRunProviderText, text => StatusSection.LastRunProviderText = text, value);
    }

    public string LastRunSymbolsText
    {
        get => StatusSection.LastRunSymbolsText;
        private set => SetBackfillSectionProperty(StatusSection.LastRunSymbolsText, text => StatusSection.LastRunSymbolsText = text, value);
    }

    public string LastRunBarsWrittenText
    {
        get => StatusSection.LastRunBarsWrittenText;
        private set => SetBackfillSectionProperty(StatusSection.LastRunBarsWrittenText, text => StatusSection.LastRunBarsWrittenText = text, value);
    }

    public string LastRunStartedText
    {
        get => StatusSection.LastRunStartedText;
        private set => SetBackfillSectionProperty(StatusSection.LastRunStartedText, text => StatusSection.LastRunStartedText = text, value);
    }

    public string LastRunCompletedText
    {
        get => StatusSection.LastRunCompletedText;
        private set => SetBackfillSectionProperty(StatusSection.LastRunCompletedText, text => StatusSection.LastRunCompletedText = text, value);
    }

    public string BackfillStatsTotalBarsText
    {
        get => StatusSection.BackfillStatsTotalBarsText;
        private set => SetBackfillSectionProperty(StatusSection.BackfillStatsTotalBarsText, text => StatusSection.BackfillStatsTotalBarsText = text, value);
    }

    public string BackfillStatsSymbolsProcessedText
    {
        get => StatusSection.BackfillStatsSymbolsProcessedText;
        private set => SetBackfillSectionProperty(StatusSection.BackfillStatsSymbolsProcessedText, text => StatusSection.BackfillStatsSymbolsProcessedText = text, value);
    }

    public string BackfillStatsRunWindowText
    {
        get => StatusSection.BackfillStatsRunWindowText;
        private set => SetBackfillSectionProperty(StatusSection.BackfillStatsRunWindowText, text => StatusSection.BackfillStatsRunWindowText = text, value);
    }

    public string BackfillStatsLastSuccessfulRunText
    {
        get => StatusSection.BackfillStatsLastSuccessfulRunText;
        private set => SetBackfillSectionProperty(StatusSection.BackfillStatsLastSuccessfulRunText, text => StatusSection.BackfillStatsLastSuccessfulRunText = text, value);
    }

    private string _startReadinessTitle = "Backfill setup incomplete";
    public string StartReadinessTitle
    {
        get => _startReadinessTitle;
        private set => SetProperty(ref _startReadinessTitle, value);
    }

    private string _startReadinessDetail = "Add at least one symbol and verify the date range before starting a historical backfill.";
    public string StartReadinessDetail
    {
        get => _startReadinessDetail;
        private set => SetProperty(ref _startReadinessDetail, value);
    }

    private string _startReadinessScopeText = "No request configured";
    public string StartReadinessScopeText
    {
        get => $"{_startReadinessScopeText} · {(ResumeFromRetainedCoverage ? "Use retained coverage" : "Refresh range")}";
        private set => SetProperty(ref _startReadinessScopeText, value);
    }

    private bool _canStartBackfill;
    public bool CanStartBackfill
    {
        get => _canStartBackfill;
        private set => SetProperty(ref _canStartBackfill, value);
    }

    private string _symbolsValidationErrorText = string.Empty;
    public string SymbolsValidationErrorText
    {
        get => _symbolsValidationErrorText;
        private set => SetProperty(ref _symbolsValidationErrorText, value);
    }

    private bool _isSymbolsValidationErrorVisible;
    public bool IsSymbolsValidationErrorVisible
    {
        get => _isSymbolsValidationErrorVisible;
        private set => SetProperty(ref _isSymbolsValidationErrorVisible, value);
    }

    private string _fromDateValidationErrorText = string.Empty;
    public string FromDateValidationErrorText
    {
        get => _fromDateValidationErrorText;
        private set => SetProperty(ref _fromDateValidationErrorText, value);
    }

    private bool _isFromDateValidationErrorVisible;
    public bool IsFromDateValidationErrorVisible
    {
        get => _isFromDateValidationErrorVisible;
        private set => SetProperty(ref _isFromDateValidationErrorVisible, value);
    }

    private string _toDateValidationErrorText = string.Empty;
    public string ToDateValidationErrorText
    {
        get => _toDateValidationErrorText;
        private set => SetProperty(ref _toDateValidationErrorText, value);
    }

    private bool _isToDateValidationErrorVisible;
    public bool IsToDateValidationErrorVisible
    {
        get => _isToDateValidationErrorVisible;
        private set => SetProperty(ref _isToDateValidationErrorVisible, value);
    }

    // ── IPageActionBarProvider implementation ──────────────────────────────────────
    public string PageTitle => "Backfill";
    public ObservableCollection<ActionEntry> Actions { get; } = new();

    // ── M1: Bindable properties for UI state previously manipulated directly in code-behind ──

    /// <summary>Displays the number of symbols entered, e.g. "3 symbols".</summary>
    private string _symbolCountText = "0 symbols";
    public string SymbolCountText
    {
        get => _symbolCountText;
        private set => SetProperty(ref _symbolCountText, value);
    }

    /// <summary>Hint text shown after the smart-range is applied.</summary>
    private string _dateRangeHintText = "Smart range uses symbol count + granularity to keep request sizes practical.";
    public string DateRangeHintText
    {
        get => _dateRangeHintText;
        private set => SetProperty(ref _dateRangeHintText, value);
    }

    // ── M1 update methods (called from code-behind after reading form controls) ──

    /// <summary>Updates the symbol count label from the parsed symbols array.</summary>
    public void UpdateSymbolCount(int count) =>
        SymbolCountText = $"{count} symbol{(count == 1 ? "" : "s")}";

    /// <summary>Updates the date-range hint text after a smart-range is applied.</summary>
    public void UpdateDateRangeHint(int lookbackDays, int symbolCount, string granularityDisplay) =>
        DateRangeHintText = $"Smart range applied: last {lookbackDays} days for {Math.Max(symbolCount, 1)} symbol(s) at {granularityDisplay} granularity.";

    public void HandleValidateData() => _navigationService.NavigateTo("DataQuality");
    public void NavigateToSchedules() => _navigationService.NavigateTo("Schedules");

    public void HandleUpdateToLatest() =>
        _notificationService.ShowNotification(
            "Recent range prepared",
            "Review the symbols, provider and dates. No download has been submitted.",
            NotificationType.Info);

    public BackfillViewModel(
        WpfServices.NotificationService notificationService,
        WpfServices.NavigationService navigationService,
        WpfServices.LoggingService loggingService,
        WpfServices.ConfigService configService,
        UiBackfillService backfillService,
        BackfillApiService backfillApiService,
        WpfServices.DesktopAuthenticationSession authenticationSession,
        WpfServices.TaskbarProgressService taskbarProgressService,
        WpfServices.ToastNotificationService toastNotificationService,
        CommandPaletteService commandPaletteService)
    {
        _notificationService = notificationService;
        _navigationService = navigationService;
        _loggingService = loggingService;
        _configService = configService;

        _backfillApiService = backfillApiService;
        _backfillService = backfillService;
        _authenticationSession = authenticationSession;
        _taskbarProgressService = taskbarProgressService;
        _toastNotificationService = toastNotificationService;
        _commandPaletteService = commandPaletteService;

        _progressPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _progressPollTimer.Tick += OnProgressPollTimerTick;
    }

    // ── Lifecycle ───────────────────────────────────────────────────────────
    public bool IsActive => _isActive;

    internal string? DraftPageTag => _backfillService.CurrentOperatorKey is { } owner ? $"Backfill.{owner}" : null;

    public CancellationToken ActivationToken => _activationCts?.Token ?? CancellationToken.None;

    public Task StartAsync(CancellationToken ct = default) => ActivateAsync(ct);

    public async Task ActivateAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        if (_isActive)
        {
            return;
        }

        _isActive = true;
        _activationCts?.Dispose();
        _activationCts = ct.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
            : new CancellationTokenSource();

        _backfillService.ProgressUpdated += OnBackfillProgressUpdated;
        _backfillService.BackfillCompleted += OnBackfillCompleted;
        _backfillApiService.ServiceUrlChanged += OnHostChanged;
        _authenticationSession.SignedOut += OnSignedOut;
        if (_displayedHostKey != _backfillApiService.CurrentHostKey ||
            _displayedOperatorKey != _backfillService.CurrentOperatorKey)
            ResetHostPresentation();
        IsWaitingForOtherHost = _backfillService.IsRunning && !_backfillService.IsCurrentRequestOnActiveHost;

        // Populate action bar.
        Actions.Clear();
        Actions.Add(new ActionEntry("Review request", new RelayCommand(ReviewDraft), "\uE70F",
            "Return to the symbols in the current draft", IsPrimary: true));
        Actions.Add(new ActionEntry("Refresh status",
            new AsyncRelayCommand(() => WpfServices.AsyncHandlerGuard.RunAsync(RefreshHostAsync, nameof(RefreshHostAsync))),
            "\uE72C", "Refresh host status, providers and recovery records"));

        var activation = ActivationToken;
        await LoadProvidersAsync(activation);
        await LoadScheduledJobsAsync(activation);
        await LoadResumableJobsAsync(activation);
        await RefreshStatusFromApiAsync(activation);
        activation.ThrowIfCancellationRequested();
        if (_backfillService.IsCurrentRequestOnActiveHost &&
            _backfillService.CurrentProgress is { } local && (_backfillService.IsRunning || HasLocalRequest))
        {
            HasLocalRequest = IsBackfillActive = !local.IsComplete;
            _showLocalResult = local.IsComplete;
            UpdateProgressDisplay(local);
            if (HasLocalRequest)
            {
                PauseButtonContent = "Pause updates";
                _progressPollTimer.Start();
            }
        }
        await RefreshProviderProgressAsync(activation);
    }

    public void Stop() => Deactivate();

    public void CancelActivation()
    {
        CancelAndDispose(Interlocked.Exchange(ref _activationCts, null));
    }

    public void Deactivate()
    {
        if (!_isActive)
        {
            return;
        }

        _isActive = false;
        InvalidatePreview();
        _progressPollTimer.Stop();
        _backfillService.ProgressUpdated -= OnBackfillProgressUpdated;
        _backfillService.BackfillCompleted -= OnBackfillCompleted;
        _backfillApiService.ServiceUrlChanged -= OnHostChanged;
        _authenticationSession.SignedOut -= OnSignedOut;
        CancelActivation();
    }

    private void OnSignedOut(object? sender, EventArgs e)
    {
        // The main window can return after another operator signs in.
        // Stop observing the old reads and remove their cached presentation.
        Deactivate();
        ResetHostPresentation();
    }

    private void OnHostChanged(object? sender, ServiceUrlChangedEventArgs e)
    {
        _ = _progressPollTimer.Dispatcher.InvokeAsync(async () =>
        {
            if (!_isActive || _isDisposed)
                return;
            ResetHostPresentation();
            var activation = ActivationToken;
            try
            {
                await RefreshHostAsync();
            }
            catch (OperationCanceledException) when (activation.IsCancellationRequested)
            {
                // This view no longer owns the read.
            }
        });
    }

    private void ResetHostPresentation()
    {
        if (_displayedHostKey is not null)
            _taskbarProgressService.Clear();
        _displayedHostKey = _backfillApiService.CurrentHostKey;
        _displayedOperatorKey = _backfillService.CurrentOperatorKey;
        ResetProviders("Reading providers from the host…");
        InvalidatePreview();
        _showLocalResult = false;
        _progressPollTimer.Stop();
        ClearLastApiStatus();
        SymbolProgress.Clear();
        ScheduledJobs.Clear();
        ResumableJobs.Clear();
        RemediationQueue.Clear();
        HasNoResumableJobs = HasNoScheduledJobs = true;
        HasProviderProgress = HasRemediationQueue = false;
        ExecutionHistoryStatus = "Loading execution history…";
        RemediationDefaultProviderText = "Automatic remediation provider unavailable";
        IsWaitingForOtherHost = _backfillService.IsRunning && !_backfillService.IsCurrentRequestOnActiveHost;
        HasLocalRequest = IsBackfillActive = IsProgressVisible =
            _backfillService.IsRunning && _backfillService.IsCurrentRequestOnActiveHost;
        OverallProgressPercent = 0;
        ProviderProgressObservedText = OverallProgressText = string.Empty;
        BackfillStatusText = "Host activity unconfirmed";
        HostStatusMessage = "Loading host status…";
        if (HasLocalRequest && _backfillService.CurrentProgress is { } local)
        {
            UpdateProgressDisplay(local);
            _progressPollTimer.Start();
        }
    }

    // ── Data loading ────────────────────────────────────────────────────────
    private string _executionHistoryStatus = "Loading execution history…";
    public string ExecutionHistoryStatus
    {
        get => _executionHistoryStatus;
        private set => SetProperty(ref _executionHistoryStatus, value);
    }

    public async Task LoadScheduledJobsAsync(CancellationToken ct = default)
    {
        var read = ++_historyRead;
        var revision = _backfillApiService.EndpointRevision;
        try
        {
            var response = await _backfillApiService.GetExecutionHistoryResponseAsync(limit: 50, ct);
            ct.ThrowIfCancellationRequested();
            if (read != _historyRead || _backfillApiService.EndpointRevision != revision)
                return;
            ScheduledJobs.Clear();
            ExecutionHistoryStatus = response?.Executions is null
                ? "Execution history unavailable. Check the service and access permissions."
                : "No recent executions returned.";
            foreach (var exec in response?.Executions ?? [])
            {
                ScheduledJobs.Add(new ScheduledJobInfo
                {
                    Name = string.IsNullOrWhiteSpace(exec.ScheduleName)
                        ? $"{exec.Status}: {exec.SymbolsProcessed} symbols"
                        : $"{exec.ScheduleName}: {exec.Status}",
                    NextRun = exec.CompletedAt is { } completed
                        ? $"Completed {FormatHelpers.FormatDisplayTimestamp(completed)}"
                        : $"Started {FormatHelpers.FormatDisplayTimestamp(exec.StartedAt)}"
                });
            }

            ApplyRemediationQueue(response);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (read != _historyRead || _backfillApiService.EndpointRevision != revision)
                return;
            ScheduledJobs.Clear();
            ApplyRemediationQueue(null);
            ExecutionHistoryStatus = "Execution history unavailable. Check the workstation service.";
            _loggingService.LogDebug(
                "Loading scheduled backfill jobs failed; API unavailable.",
                ("exception", ex.GetType().Name),
                ("message", RuntimeDiagnosticRedactor.SanitizeText(ex.Message)));
        }

        HasNoScheduledJobs = ScheduledJobs.Count == 0;
    }

    public async Task LoadResumableJobsAsync(CancellationToken ct = default)
    {
        var read = ++_recoveryRead;
        try
        {
            var resumable = await _backfillService.GetResumableJobsAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (read != _recoveryRead)
                return;
            ResumableJobs.Clear();
            var hostKey = _backfillApiService.CurrentHostKey;
            foreach (var job in resumable)
                ResumableJobs.Add(BuildRecoveryRow(job, hostKey));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (read != _recoveryRead)
                return;
            ResumableJobs.Clear();
            _notificationService.ShowNotification("Recovery files unavailable",
                "Check local storage permissions before starting another backfill.", NotificationType.Warning);
            _loggingService.LogDebug(
                "Loading resumable backfill jobs failed; checkpoint storage unavailable.",
                ("exception", ex.GetType().Name),
                ("message", RuntimeDiagnosticRedactor.SanitizeText(ex.Message)));
        }

        HasNoResumableJobs = ResumableJobs.Count == 0;
    }

    internal static ResumableJobInfo BuildRecoveryRow(BackfillCheckpoint job, string hostKey) => new()
    {
        JobId = job.JobId,
        Provider = job.Provider,
        Status = job.Status.ToString(),
        CreatedAt = FormatHelpers.FormatDisplayTimestamp(job.CreatedAt),
        SymbolsSummary = $"{job.SymbolCheckpoints.Count - job.PendingCount} of {job.SymbolCheckpoints.Count} processed · {job.PendingCount} remaining",
        RemainingSymbols = string.Join(", ", job.GetRemainingSymbols()),
        PendingCount = job.PendingCount,
        TotalBarsDownloaded = job.TotalBarsDownloaded,
        DateRange = $"{job.FromDate:yyyy-MM-dd} — {job.ToDate:yyyy-MM-dd}",
        Interval = job.RequestVersion == BackfillCheckpoint.CurrentRequestVersion && !string.IsNullOrWhiteSpace(job.Granularity)
            ? GetGranularityDisplay(job.Granularity) : "Interval unavailable",
        ResumeBlockReason = job.CheckResumeHost(hostKey),
        LastIssue = string.Join(Environment.NewLine, new[] { job.ErrorMessage }
            .Concat(job.SymbolCheckpoints.Where(s => !string.IsNullOrWhiteSpace(s.ErrorMessage))
                .Select(s => $"{s.Symbol} · {s.ErrorMessage}")).Where(issue => !string.IsNullOrWhiteSpace(issue)))
    };

    private string _hostStatusMessage = "Loading host status…";
    public string HostStatusMessage
    {
        get => _hostStatusMessage;
        private set => SetProperty(ref _hostStatusMessage, value);
    }

    public async Task RefreshHostAsync()
    {
        var ct = ActivationToken;
        try
        {
            await Task.WhenAll(LoadProvidersAsync(ct), LoadResumableJobsAsync(ct), RefreshStatusFromApiAsync(ct),
                RefreshProviderProgressAsync(ct), LoadScheduledJobsAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The activation ended while refreshing.
        }
    }

    public async Task RefreshStatusFromApiAsync(CancellationToken ct = default)
    {
        var read = ++_statusRead;
        var revision = _backfillApiService.EndpointRevision;
        try
        {
            var response = await _backfillApiService.GetLastStatusResponseAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (read != _statusRead || _backfillApiService.EndpointRevision != revision)
                return;
            if (response.Success && response.Data is { } lastStatus)
            {
                UpdateLastApiStatus(lastStatus);
            }
            else
            {
                ClearLastApiStatus();
                HostStatusMessage = response.StatusCode switch
                {
                    404 => "No completed backfill was returned for this host.",
                    401 or 403 => "Sign in and check access to historical data to view the last run.",
                    _ => "Last run unavailable. Check the connection and refresh status."
                };
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            if (read == _statusRead && _backfillApiService.EndpointRevision == revision)
                ClearLastApiStatus();
        }
    }

    public async Task RefreshProviderProgressAsync(CancellationToken ct = default)
    {
        var read = ++_progressRead;
        var revision = _backfillApiService.EndpointRevision;
        try
        {
            var progress = await _backfillApiService.GetProgressAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (read != _progressRead || _backfillApiService.EndpointRevision != revision)
                return;
            ApplyProviderProgress(progress);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (read == _progressRead && _backfillApiService.EndpointRevision == revision)
                ApplyProviderProgress(null);
            _loggingService.LogDebug(
                "Loading typed provider-attempt progress failed.",
                ("exception", ex.GetType().Name),
                ("message", RuntimeDiagnosticRedactor.SanitizeText(ex.Message)));
        }
    }

    internal void ApplyProviderProgress(BackfillRunProgressResponse? response)
    {
        // A busy host can still return a previous request's provider tracker.
        // Even identical symbols and dates cannot tie it to our in-flight POST.
        if (HasLocalRequest)
            return;
        if (response?.ProviderProgress is not { Symbols: not null } snapshot)
        {
            IsBackfillActive = false;
            _progressPollTimer.Stop();
            if (!_showLocalResult)
            {
                SymbolProgress.Clear();
                HasProviderProgress = IsProgressVisible = false;
                _taskbarProgressService.Clear();
            }
            BackfillStatusText = "Host activity unavailable · refresh status";
            return;
        }
        if (_showLocalResult)
        {
            // Keep the result visible but gate new work while another host job is active.
            if (!HasLocalRequest)
            {
                IsBackfillActive = response.IsActive;
                if (response.IsActive)
                {
                    BackfillStatusText = "Host busy · showing previous request";
                    _progressPollTimer.Start();
                }
                else
                {
                    _progressPollTimer.Stop();
                    BackfillStatusText = _backfillService.CurrentProgress?.Status ?? "Request finished";
                }
            }
            return;
        }
        var rows = BackfillPresentationService.BuildSymbolProgress(response);
        SymbolProgress.Clear();
        foreach (var row in rows)
        {
            SymbolProgress.Add(new SymbolProgressInfo
            {
                Symbol = row.Symbol,
                RangeText = row.RangeText,
                CurrentProvider = row.CurrentProvider,
                FallbackAttemptText = row.FallbackAttemptText,
                RetryText = row.RetryText,
                Progress = row.PercentComplete,
                ProgressText = row.ProgressText,
                BarsText = row.BarsText,
                StatusText = row.LiveState,
                TimeText = row.LastUpdatedText,
                ErrorText = RuntimeDiagnosticRedactor.SanitizeText(row.Error),
                StatusBackground = BuildProgressStatusBackground(row.LiveState)
            });
        }

        HasProviderProgress = rows.Count > 0;
        IsProgressVisible = HasProviderProgress;
        IsBackfillActive = response.IsActive;
        OverallProgressPercent = Math.Clamp(snapshot.OverallPercentComplete, 0d, 100d);
        OverallProgressText = $"Last provider snapshot · {snapshot.CompletedSymbols:N0} / {snapshot.TotalSymbols:N0} symbols complete · {OverallProgressPercent:N1}%";
        ProviderProgressObservedText = $"{FormatHelpers.FormatDisplayTimestamp(snapshot.Timestamp)} · {snapshot.DroppedProviderNotifications:N0} notifications dropped";

        if (response.IsActive)
        {
            BackfillStatusText = "Host busy · last snapshot may describe a previous run";
            _taskbarProgressService.SetIndeterminate();
            _progressPollTimer.Start();
        }
        else
        {
            _progressPollTimer.Stop();
            _taskbarProgressService.Clear();
            BackfillStatusText = "Host idle";
        }
    }

    internal void ApplyRemediationQueue(BackfillExecutionHistoryResponse? response)
    {
        var defaultProvider = response?.AutoRemediation?.DefaultProvider;
        RemediationDefaultProviderText = string.IsNullOrWhiteSpace(defaultProvider)
            ? "Automatic remediation provider unavailable" : $"Automatic remediation default: {defaultProvider}";

        RemediationQueue.Clear();
        foreach (var row in BackfillPresentationService.BuildRemediationQueue(response))
        {
            RemediationQueue.Add(row);
        }

        HasRemediationQueue = RemediationQueue.Count > 0;
    }

    private static SolidColorBrush BuildProgressStatusBackground(string? status) =>
        status?.ToLowerInvariant() switch
        {
            "completed" => new SolidColorBrush(Color.FromArgb(40, 63, 185, 80)),
            "failed" => new SolidColorBrush(Color.FromArgb(40, 244, 67, 54)),
            "running" or "downloading" or "requesting" => new SolidColorBrush(Color.FromArgb(40, 33, 150, 243)),
            "skipped" => new SolidColorBrush(Color.FromArgb(40, 255, 193, 7)),
            _ => new SolidColorBrush(Color.FromArgb(40, 139, 148, 158))
        };

    // ── Backfill control ────────────────────────────────────────────────────
    private void UpdateLastApiStatus(BackfillResultDto status)
    {
        LastApiStatus = status;
        HasApiStatus = true;
        LastStatusVisibility = Visibility.Visible;
        EmptyStatusVisibility = Visibility.Collapsed;
        var passed = BackfillResultEvidence.HasPassedHostChecks(status);
        LastRunStatusText = !status.Success ? "Failed" : passed ? "Host checks passed" : "Review coverage";
        LastRunStatusBrush = !status.Success ? new SolidColorBrush(Color.FromRgb(244, 67, 54))
            : passed ? new SolidColorBrush(Color.FromRgb(63, 185, 80)) : new SolidColorBrush(Color.FromRgb(255, 193, 7));
        LastRunProviderText = status.Provider ?? "Unknown";
        LastRunSymbolsText = status.Symbols is { Length: > 0 }
            ? string.Join(", ", status.Symbols)
            : "N/A";
        LastRunBarsWrittenText = status.BarsWritten.ToString("N0");
        LastRunStartedText = FormatHelpers.FormatDisplayTimestamp(status.StartedUtc, "Unknown");
        LastRunCompletedText = FormatHelpers.FormatDisplayTimestamp(status.CompletedUtc, "N/A");
        ApplyBackfillStats(BuildBackfillStats(status));
    }

    private void ClearLastApiStatus()
    {
        HostStatusMessage = "Last run unavailable. Check the connection and refresh status.";
        LastApiStatus = null;
        HasApiStatus = false;
        LastStatusVisibility = Visibility.Collapsed;
        EmptyStatusVisibility = Visibility.Visible;
        LastRunStatusText = string.Empty;
        LastRunStatusBrush = Brushes.Transparent;
        LastRunProviderText = "Unknown";
        LastRunSymbolsText = "N/A";
        LastRunBarsWrittenText = "0";
        LastRunStartedText = "Unknown";
        LastRunCompletedText = "N/A";
        ApplyBackfillStats(BuildBackfillStats(null));
    }

    public static BackfillStatsPresentation BuildBackfillStats(BackfillResultDto? status)
    {
        if (status is null)
        {
            return new BackfillStatsPresentation(
                "--",
                "--",
                "No run loaded",
                "No successful run loaded");
        }

        var symbolCount = CountDistinctSymbols(status);
        var symbolsText = symbolCount == 0
            ? "No symbols reported"
            : $"{symbolCount:N0} symbol{(symbolCount == 1 ? string.Empty : "s")}";

        var runWindowText = (status.StartedUtc, status.CompletedUtc) switch
        {
            ({ } started, { } completed) => $"{FormatHelpers.FormatDisplayTimestamp(started)} to {FormatHelpers.FormatDisplayTimestamp(completed)}",
            ({ } started, null) => $"Started {FormatHelpers.FormatDisplayTimestamp(started)}",
            _ => "Window unavailable"
        };

        var lastSuccessfulRunText = status.Success
            ? FormatHelpers.FormatDisplayTimestamp(status.CompletedUtc, "Completed; timestamp unavailable")
            : "Latest run failed";

        return new BackfillStatsPresentation(
            status.BarsWritten.ToString("N0"),
            symbolsText,
            runWindowText,
            lastSuccessfulRunText);
    }

    private void ApplyBackfillStats(BackfillStatsPresentation stats)
    {
        BackfillStatsTotalBarsText = stats.TotalBarsText;
        BackfillStatsSymbolsProcessedText = stats.SymbolsProcessedText;
        BackfillStatsRunWindowText = stats.RunWindowText;
        BackfillStatsLastSuccessfulRunText = stats.LastSuccessfulRunText;
    }

    private static int CountDistinctSymbols(BackfillResultDto status)
    {
        var symbols = status.Symbols is { Length: > 0 }
            ? status.Symbols
            : status.SymbolResults?.Select(result => result.Symbol).ToArray();

        return symbols?
            .Where(symbol => !string.IsNullOrWhiteSpace(symbol))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count() ?? 0;
    }

    private bool _resumeFromRetainedCoverage;

    public bool ResumeFromRetainedCoverage
    {
        get => _resumeFromRetainedCoverage;
        set
        {
            if (SetProperty(ref _resumeFromRetainedCoverage, value))
            {
                InvalidatePreview();
                RaisePropertyChanged(nameof(StartReadinessScopeText));
            }
        }
    }

    public async Task StartBackfillAsync(
        string[] symbols,
        string provider,
        DateTime fromDate,
        DateTime toDate,
        string granularity, CancellationToken ct = default)
    {
        if (IsBackfillActive || IsWaitingForOtherHost)
            return;
        BeginLocalRequest($"{fromDate:yyyy-MM-dd} — {toDate:yyyy-MM-dd}", GetGranularityDisplay(granularity));
        BackfillStatusText = "Running...";
        OverallProgressText = $"Overall: 0 / {symbols.Length} symbols complete";
        OverallProgressPercent = 0;
        IsBackfillActive = true;
        IsProgressVisible = true;
        _taskbarProgressService.SetIndeterminate();

        _notificationService.ShowNotification(
            "Backfill Started",
            $"Downloading data for {symbols.Length} symbols...",
            NotificationType.Info);

        _progressPollTimer.Start();

        try
        {
            await _backfillService.StartBackfillAsync(
                symbols.Select(s => s.Trim().ToUpperInvariant()).ToArray(),
                provider,
                fromDate,
                toDate,
                granularity,
                ResumeFromRetainedCoverage,
                ct: ct);
        }
        catch (OperationCanceledException)
        {
            _progressPollTimer.Stop();
            BackfillStatusText = "Cancelled";
            HasLocalRequest = IsBackfillActive = false;
            _taskbarProgressService.Clear();
        }
        catch (Exception ex)
        {
            _progressPollTimer.Stop();
            BackfillStatusText = "Failed";
            HasLocalRequest = IsBackfillActive = false;
            _taskbarProgressService.SetError();

            _notificationService.ShowNotification(
                "Backfill Failed",
                RuntimeDiagnosticRedactor.SanitizeText(ex.Message),
                NotificationType.Error);
        }
    }

    private void BeginLocalRequest(string range, string interval)
    {
        _localAttempt++;
        InvalidatePreview();
        _showLocalResult = false;
        HasLocalRequest = true;
        _requestRange = range;
        SymbolProgress.Clear();
        HasProviderProgress = false;
        ProviderProgressObservedText = $"Requested {interval} · awaiting host evidence";
        PauseButtonContent = "Pause updates";
    }

    public void PauseOrResumeBackfill()
    {
        if (!HasLocalRequest)
            return;
        // The synchronous run endpoint does not have a server pause command.
        if (_progressPollTimer.IsEnabled)
        {
            _progressPollTimer.Stop();
            PauseButtonContent = "Resume updates";
            BackfillStatusText = "Updates paused · request continues";
        }
        else
        {
            _progressPollTimer.Start();
            PauseButtonContent = "Pause updates";
            BackfillStatusText = "Awaiting request result";
        }
    }

    public void CancelBackfill()
    {
        if (!_isActive || !HasLocalRequest)
            return;
        // A modal confirmation can pump completion and navigation events. Never apply
        // the answer to a subsequent request or to a desk that has changed owners.
        var attempt = _localAttempt;
        var owner = _backfillService.CurrentOperatorKey;
        var activation = ActivationToken;
        if (ConfirmStopWaiting?.Invoke() != true || activation.IsCancellationRequested ||
            !HasLocalRequest || attempt != _localAttempt || owner != _backfillService.CurrentOperatorKey)
            return;
        BackfillStatusText = "Stopping the local wait…";
        _backfillService.Cancel();
    }

    public async Task ResumeJobAsync(ResumableJobInfo job, CancellationToken ct = default)
    {
        if (!job.CanResume)
        {
            _notificationService.ShowNotification("Review backfill", job.ResumeBlockReason ?? "No remaining symbols.", NotificationType.Warning);
            return;
        }
        if (IsBackfillActive || _backfillService.IsRunning || _backfillService.IsPaused)
        {
            _notificationService.ShowNotification(
                "Cannot Resume",
                "A backfill operation is already running. Cancel or wait for it to finish.",
                NotificationType.Warning);
            return;
        }

        try
        {
            BeginLocalRequest(job.DateRange, job.Interval);
            BackfillStatusText = $"Resuming ({job.PendingCount} symbols remaining)...";
            IsBackfillActive = true;
            IsProgressVisible = true;
            _taskbarProgressService.SetIndeterminate();

            _notificationService.ShowNotification(
                "Resuming Backfill",
                $"Resuming job from checkpoint: {job.PendingCount} symbols remaining.",
                NotificationType.Info);

            _progressPollTimer.Start();
            await _backfillService.ResumeBackfillAsync(job.JobId, ct: ct);
        }
        catch (OperationCanceledException)
        {
            _progressPollTimer.Stop();
            BackfillStatusText = "Cancelled";
            HasLocalRequest = IsBackfillActive = false;
            _taskbarProgressService.Clear();
        }
        catch (Exception ex)
        {
            _progressPollTimer.Stop();
            BackfillStatusText = "Resume Failed";
            HasLocalRequest = IsBackfillActive = false;
            _taskbarProgressService.SetError();

            _notificationService.ShowNotification("Resume Failed", RuntimeDiagnosticRedactor.SanitizeText(ex.Message), NotificationType.Error);
        }
    }

    public void DismissJob(ResumableJobInfo job)
    {
        ResumableJobs.Remove(job);
        HasNoResumableJobs = ResumableJobs.Count == 0;
        _notificationService.ShowNotification(
            "Request hidden until refresh",
            "The recovery record remains on disk.",
            NotificationType.Info);
    }

    // ── Progress event handlers ─────────────────────────────────────────────
    private void OnBackfillProgressUpdated(object? sender, UiBackfillProgressEventArgs e)
    {
        if (e.Progress == null)
            return;
        _ = System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            if (_isActive && _backfillService.IsCurrentRequestOnActiveHost && ReferenceEquals(e.Progress, _backfillService.CurrentProgress))
                UpdateProgressDisplay(e.Progress);
        });
    }

    private void UpdateProgressDisplay(Meridian.Contracts.Backfill.BackfillProgress progress)
    {
        if (_backfillService.CurrentRequestScope is { } scope)
        {
            _requestRange = $"{scope.From:yyyy-MM-dd} — {scope.To:yyyy-MM-dd}";
            if (!progress.IsComplete)
                ProviderProgressObservedText = $"{GetGranularityDisplay(scope.Interval)} · " +
                    (scope.UseRetainedCoverage ? "checking retained coverage" : "refreshing range");
        }
        BackfillStatusText = progress.Status;
        OverallProgressText = progress.IsComplete
            ? $"{progress.CompletedSymbols:N0} of {progress.TotalSymbols:N0} symbols passed host checks"
            : $"Awaiting host result for {progress.TotalSymbols:N0} symbols";
        OverallProgressPercent = progress.ProgressPercent;
        if (!progress.IsComplete)
            _taskbarProgressService.SetIndeterminate();
        else
        {
            _showLocalResult = true;
            ProviderProgressObservedText = progress.Status == BackfillJobStatus.Cancelled
                ? "Local request cancelled · check host coverage"
                : progress.Status == BackfillJobStatus.Completed
                    ? $"Request result · {progress.DownloadedBars:N0} new writes · check session gaps"
                    : "Request incomplete · verify host coverage";
        }

        SymbolProgress.Clear();
        foreach (var row in progress.SymbolProgress ?? [])
            SymbolProgress.Add(BuildRequestRow(row, _requestRange, progress.CurrentProvider));
        HasProviderProgress = IsProgressVisible = SymbolProgress.Count > 0;
    }

    internal static SymbolProgressInfo BuildRequestRow(
        SymbolBackfillProgress row, string range, string? provider)
    {
        var passed = row.Status is SymbolBackfillStatus.Completed or SymbolBackfillStatus.Skipped;
        var state = row.Status switch
        {
            SymbolBackfillStatus.Skipped => "Skipped by host",
            SymbolBackfillStatus.Pending when row.ErrorMessage is not null => "Needs review",
            _ => row.Status
        };
        return new SymbolProgressInfo
        {
            Symbol = row.Symbol,
            RangeText = range,
            CurrentProvider = row.Provider ?? provider ?? "Unavailable",
            FallbackAttemptText = "—",
            Progress = row.Progress,
            ProgressText = passed ? "100%" : "—",
            BarsText = row.Status switch
            {
                SymbolBackfillStatus.Completed => $"{row.BarsDownloaded:N0} retained",
                SymbolBackfillStatus.Skipped => "0 fetched",
                _ => "—"
            },
            StatusText = state,
            TimeText = row.CompletedAt.HasValue ? FormatHelpers.FormatDisplayTimestamp(row.CompletedAt.Value) : "—",
            RetryText = "—",
            ErrorText = row.ErrorMessage ?? string.Empty,
            StatusBackground = BuildProgressStatusBackground(row.Status)
        };
    }

    private void OnBackfillCompleted(object? sender, UiBackfillCompletedEventArgs e)
    {
        _ = System.Windows.Application.Current?.Dispatcher.InvokeAsync(async () =>
        {
            if (!_isActive || !ReferenceEquals(e.Progress, _backfillService.CurrentProgress))
                return;
            if (!_backfillService.IsCurrentRequestOnActiveHost)
            {
                IsWaitingForOtherHost = false;
                await RefreshHostAsync();
                return;
            }
            _progressPollTimer.Stop();
            HasLocalRequest = IsBackfillActive = false;
            _showLocalResult = true;

            if (e.Success)
            {
                _taskbarProgressService.Clear();
                BackfillStatusText = "Completed";
                _notificationService.ShowNotification(
                    "Backfill Complete",
                    $"{e.Progress?.CompletedSymbols ?? 0} symbols passed host checks · {e.Progress?.DownloadedBars ?? 0:N0} new bars.",
                    NotificationType.Success);

                var symbolCount = e.Progress?.CompletedSymbols ?? 0;
                var barsWritten = e.Progress?.DownloadedBars ?? 0L;
                var duration = e.Progress?.CompletedAt.HasValue == true
                    ? e.Progress.CompletedAt.Value - e.Progress.StartedAt
                    : TimeSpan.Zero;
                _toastNotificationService.ShowBackfillComplete(symbolCount, barsWritten, duration);
            }
            else if (e.WasCancelled)
            {
                _taskbarProgressService.Clear();
                BackfillStatusText = "Local request cancelled";
                _notificationService.ShowNotification("Check host coverage", e.Progress?.ErrorMessage ?? "Host outcome unknown.", NotificationType.Warning);
            }
            else
            {
                _taskbarProgressService.SetError();
                BackfillStatusText = "Review coverage";
                _notificationService.ShowNotification(
                    "Review backfill coverage",
                    e.Error?.Message ?? "Unknown error occurred.",
                    NotificationType.Error);
            }

            var activation = ActivationToken;
            try
            {
                await LoadResumableJobsAsync(activation);
                await RefreshStatusFromApiAsync(activation);
                await LoadScheduledJobsAsync(activation);
            }
            catch (OperationCanceledException) when (activation.IsCancellationRequested)
            {
                // Navigation ended this view's refresh.
            }
        });
    }

    // E1: async void swallows exceptions — the handler delegates to a testable async Task method
    //     that is wrapped in try/catch so poll failures are logged rather than silently lost.
    private async void OnProgressPollTimerTick(object? sender, EventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(() => ProgressPollTimerTickCoreAsync(sender, e), nameof(OnProgressPollTimerTick)).ConfigureAwait(true);

    private async System.Threading.Tasks.Task ProgressPollTimerTickCoreAsync(object? sender, EventArgs e)
    {
        await TickPollAsync();
    }

    /// <summary>
    /// Testable poll body extracted from the async-void timer handler.
    /// </summary>
    internal async Task TickPollAsync()
    {
        if (_isPolling)
            return;
        _isPolling = true;
        try
        {
            var activation = ActivationToken;
            await RefreshStatusFromApiAsync(activation);
            await RefreshProviderProgressAsync(activation);
            await LoadScheduledJobsAsync(activation);
        }
        catch (OperationCanceledException)
        {
            // Cancellation is expected when polling is torn down; benign.
            _loggingService.LogDebug(
                "Backfill progress poll cancelled.",
                ("view", GetType().Name));
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning("Progress poll tick failed", ("Error", RuntimeDiagnosticRedactor.SanitizeText(ex.Message)));
        }
        finally
        {
            _isPolling = false;
        }
    }

    private CancellationTokenSource? _previewCts;

    private void InvalidatePreview()
    {
        _previewCts?.Cancel();
        _previewCts = null;
        IsGapAnalysisCardVisible = IsGapListVisible = false;
        GapItems.Clear();
        GapAnalysisSummaryText = GapActionHintText = string.Empty;
    }

    public async Task PreviewRequestAsync(BackfillStartRequest request)
    {
        InvalidatePreview();
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(ActivationToken);
        _previewCts = pending;
        IsGapAnalysisCardVisible = true;
        GapAnalysisSummaryText = "Checking file dates and provider quota…";
        try
        {
            var preview = await _backfillApiService.PreviewAsync(request.Provider, request.Symbols, request.FromDate,
                request.ToDate, request.Granularity, ResumeFromRetainedCoverage, pending.Token);
            if (pending.IsCancellationRequested || !ReferenceEquals(_previewCts, pending))
                return;

            GapAnalysisSummaryText = preview.Summary;
            GapActionHintText = preview.Guidance;
            foreach (var row in preview.Rows)
            {
                GapItems.Add(new GapAnalysisItem
                {
                    Symbol = row.Symbol,
                    EstimatedBars = row.EstimatedBars,
                    FileCount = row.FileCount,
                    FileRange = row.FileRange
                });
            }
            IsGapListVisible = GapItems.Count > 0;
        }
        catch (OperationCanceledException) when (pending.IsCancellationRequested)
        {
            // Navigation, edits or a newer request superseded this preview.
        }
        finally
        {
            if (ReferenceEquals(_previewCts, pending))
                _previewCts = null;
        }
    }

    // ── UI hint helpers ─────────────────────────────────────────────────────
    public void UpdateGranularityHint(string granularity)
    {
        GranularityHintText = granularity switch
        {
            "1Min" => "1-minute data is best for short tactical windows (typically days to a few weeks).",
            "5Min" => "5-minute data balances detail and request size for multi-week backfills and focused intraday studies.",
            "15Min" => "15-minute data balances detail and request size for multi-week to multi-month backfills.",
            "30Min" => "30-minute data works well for multi-month backfills where you still want intraday structure.",
            "Hourly" => "Hourly data is well-suited for trend/rotation systems over months.",
            "4Hour" => "4-hour data compresses hourly sessions into broader trend bars while keeping partial close buckets.",
            _ => "Daily is recommended for broad symbol lists and long history windows."
        };
    }

    public void UpdateStartSetupState(
        string? symbolsText,
        DateTime? fromDate,
        DateTime? toDate,
        string? providerDisplay,
        string? provider,
        string? granularity)
    {
        InvalidatePreview();
        var state = BuildStartSetupState(symbolsText, fromDate, toDate, providerDisplay, provider, granularity);
        var choice = Providers.SingleOrDefault(p => p.Name == provider);
        if (choice is null || !choice.Supports(granularity ?? "Daily"))
            state = state with
            {
                CanStart = false,
                ReadinessTitle = "Backfill setup incomplete",
                ReadinessDetail = choice is null ? "Select a provider listed by this host."
                    : $"Choose an interval supported by {choice.Label}. {choice.Guidance}"
            };
        ApplyStartSetupState(state);
    }

    private void ApplyStartSetupState(BackfillStartSetupState state)
    {
        _lastStartSetupCanStart = state.CanStart;
        CanStartBackfill = state.CanStart && !IsBackfillActive && !IsWaitingForOtherHost;
        SymbolCountText = state.SymbolCountText;
        StartReadinessTitle = state.ReadinessTitle;
        StartReadinessDetail = state.ReadinessDetail;
        StartReadinessScopeText = state.ScopeText;
        SymbolsValidationErrorText = state.SymbolsValidationError;
        IsSymbolsValidationErrorVisible = state.IsSymbolsValidationErrorVisible;
        FromDateValidationErrorText = state.FromDateValidationError;
        IsFromDateValidationErrorVisible = state.IsFromDateValidationErrorVisible;
        ToDateValidationErrorText = state.ToDateValidationError;
        IsToDateValidationErrorVisible = state.IsToDateValidationErrorVisible;
    }

    public static (DateTime From, DateTime To) ComputeSmartRange(string granularity, int symbolCount)
    {
        var lookbackDays = granularity switch
        {
            "1Min" => symbolCount > 20 ? 3 : symbolCount > 5 ? 7 : 14,
            "5Min" => symbolCount > 30 ? 14 : symbolCount > 10 ? 30 : 60,
            "15Min" => symbolCount > 20 ? 14 : symbolCount > 5 ? 30 : 60,
            "30Min" => symbolCount > 30 ? 30 : symbolCount > 10 ? 90 : 180,
            "Hourly" => symbolCount > 50 ? 30 : symbolCount > 10 ? 90 : 180,
            "4Hour" => symbolCount > 75 ? 90 : symbolCount > 20 ? 180 : 365,
            _ => symbolCount > 100 ? 365 : symbolCount > 30 ? 365 * 2 : 365 * 5
        };
        return (DateTime.Today.AddDays(-lookbackDays), DateTime.Today);
    }

    public static string GetGranularityDisplay(string granularity) => granularity switch
    {
        "1Min" => "1-minute",
        "5Min" => "5-minute",
        "15Min" => "15-minute",
        "30Min" => "30-minute",
        "Hourly" => "hourly",
        "4Hour" => "4-hour",
        "Daily" => "daily",
        _ => granularity.ToLowerInvariant()
    };

    public static BackfillStartSetupState BuildStartSetupState(
        string? symbolsText,
        DateTime? fromDate,
        DateTime? toDate,
        string? providerDisplay,
        string? provider,
        string? granularity)
    {
        var symbols = ParseSymbols(symbolsText);
        var resolvedFromDate = fromDate ?? DateTime.Today.AddDays(-30);
        var resolvedToDate = toDate ?? DateTime.Today;
        var symbolCountText = $"{symbols.Length} symbol{(symbols.Length == 1 ? "" : "s")}";

        var symbolsValidationError = symbols.Length == 0
            ? "Please enter at least one symbol"
            : string.Empty;
        var fromDateValidationError = string.Empty;
        var toDateValidationError = string.Empty;

        if (resolvedFromDate > resolvedToDate)
        {
            fromDateValidationError = "From date must be earlier than To date";
            toDateValidationError = "To date must be on or after From date";
        }

        var providerName = ResolveProviderDisplay(providerDisplay, provider);
        var granularityDisplay = GetGranularityDisplay(granularity ?? "Daily");
        var dateScope = $"{resolvedFromDate:MMM d, yyyy} to {resolvedToDate:MMM d, yyyy}";
        var canStart = string.IsNullOrWhiteSpace(symbolsValidationError)
            && string.IsNullOrWhiteSpace(fromDateValidationError)
            && string.IsNullOrWhiteSpace(toDateValidationError);

        var symbolScope = symbols.Length switch
        {
            0 => "No symbols selected",
            1 => symbols[0],
            <= 3 => string.Join(", ", symbols),
            _ => $"{symbols.Length} symbols"
        };

        var readinessTitle = canStart
            ? "Backfill ready"
            : "Backfill setup incomplete";
        var readinessDetail = symbols.Length == 0
            ? "Add at least one symbol before starting a historical backfill."
            : resolvedFromDate > resolvedToDate
                ? "Fix the date range before starting the backfill."
                : $"Ready to request {granularityDisplay} history for {symbolScope} from {providerName}.";
        var scopeText = canStart
            ? $"{symbolScope} - {dateScope} - {granularityDisplay} - {providerName}"
            : $"{symbolScope} - {dateScope}";

        return new BackfillStartSetupState(
            canStart,
            readinessTitle,
            readinessDetail,
            scopeText,
            symbolCountText,
            symbolsValidationError,
            !string.IsNullOrWhiteSpace(symbolsValidationError),
            fromDateValidationError,
            !string.IsNullOrWhiteSpace(fromDateValidationError),
            toDateValidationError,
            !string.IsNullOrWhiteSpace(toDateValidationError));
    }

    public bool TryCreateStartRequest(
        string? symbolsText,
        DateTime? fromDate,
        DateTime? toDate,
        string? provider,
        string? granularity,
        out BackfillStartRequest request,
        out string? symbolValidationError,
        out string? fromDateValidationError,
        out string? toDateValidationError)
    {
        request = default;
        symbolValidationError = null;
        fromDateValidationError = null;
        toDateValidationError = null;

        if (string.IsNullOrWhiteSpace(symbolsText))
        {
            symbolValidationError = "Please enter at least one symbol";
            return false;
        }

        var symbols = ParseSymbols(symbolsText);

        if (symbols.Length == 0)
        {
            symbolValidationError = "Please enter at least one symbol";
            return false;
        }

        var resolvedFromDate = fromDate ?? DateTime.Today.AddDays(-30);
        var resolvedToDate = toDate ?? DateTime.Today;

        if (resolvedFromDate > resolvedToDate)
        {
            fromDateValidationError = "From date must be earlier than To date";
            toDateValidationError = "To date must be on or after From date";
            return false;
        }

        var choice = Providers.SingleOrDefault(p => p.Name == provider);
        if (choice is null || !choice.Supports(granularity ?? "Daily"))
            return false;
        request = new BackfillStartRequest(
            symbols,
            choice.Name,
            resolvedFromDate,
            resolvedToDate,
            granularity ?? "Daily");

        return true;
    }

    private static string[] ParseSymbols(string? symbolsText) =>
        (symbolsText ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(symbol => symbol.Trim().ToUpperInvariant())
            .Where(symbol => !string.IsNullOrWhiteSpace(symbol))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static string ResolveProviderDisplay(string? providerDisplay, string? provider)
    {
        if (!string.IsNullOrWhiteSpace(providerDisplay))
            return providerDisplay.Trim();

        return provider switch
        {
            "composite" => "Multi-Source",
            "yahoo" => "Yahoo Finance",
            "stooq" => "Stooq",
            "nasdaq" => "Nasdaq Data Link",
            _ => string.IsNullOrWhiteSpace(provider) ? "selected provider" : provider
        };
    }

    public async Task<string[]> ReadConfiguredSymbolsAsync(CancellationToken ct)
    {
        try
        {
            var configured = await _configService.GetConfiguredSymbolsAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (configured.Length > 0)
            {
                var symbols = UnqualifiedSymbols(configured);
                if (symbols.Length == 0)
                    _notificationService.ShowNotification("Review configured instruments",
                        "A symbol is missing, repeated, or qualified by contract, currency or venue. Enter the provider’s exact symbols. Your draft is unchanged.",
                        NotificationType.Warning);
                return symbols;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return [];
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning("Failed to load configured symbols for backfill page", ("Error", RuntimeDiagnosticRedactor.SanitizeText(ex.Message)));
        }

        _notificationService.ShowNotification("Configured symbols unavailable",
            "No usable symbol list was found in the local configuration. Enter symbols or review the configuration. Your draft is unchanged.",
            NotificationType.Warning);
        return [];
    }

    // The backfill request accepts provider symbols only. Dropping an expiry, strike or
    // venue could silently turn a configured contract into a request for its underlying.
    internal static string[] UnqualifiedSymbols(IEnumerable<SymbolConfigDto> configured)
    {
        var symbols = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var instrument in configured)
        {
            if (instrument is null || string.IsNullOrWhiteSpace(instrument.Symbol) || instrument.Symbol.Contains(',') ||
                !string.Equals(instrument.SecurityType, "STK", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(instrument.Exchange, "SMART", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(instrument.Currency, "USD", StringComparison.OrdinalIgnoreCase) ||
                !string.IsNullOrWhiteSpace(instrument.PrimaryExchange) || !string.IsNullOrWhiteSpace(instrument.LocalSymbol) ||
                !string.IsNullOrWhiteSpace(instrument.InstrumentType) || !string.IsNullOrWhiteSpace(instrument.LastTradeDateOrContractMonth) ||
                !string.IsNullOrWhiteSpace(instrument.Right) || !string.IsNullOrWhiteSpace(instrument.OptionStyle) ||
                !string.IsNullOrWhiteSpace(instrument.UnderlyingSymbol) || instrument.Strike.HasValue || instrument.Multiplier.HasValue ||
                !seen.Add(instrument.Symbol.Trim()))
                return [];
            symbols.Add(instrument.Symbol.Trim());
        }
        return symbols.ToArray();
    }

    internal static string AppendSymbols(string? existingSymbolsText, params string[] symbolsToAppend) =>
        symbolsToAppend.Length == 0 ? existingSymbolsText ?? string.Empty :
            string.Join(", ", ParseSymbols($"{existingSymbolsText},{string.Join(",", symbolsToAppend)}"));

    public (DateTime From, DateTime To, string SymbolsText) BuildLatestUpdatePreset(string? existingSymbolsText) =>
        (DateTime.Today.AddDays(-5), DateTime.Today, string.Join(", ", ParseSymbols(existingSymbolsText)));

    // ── Navigation helper ───────────────────────────────────────────────────
    public void NavigateToOwnedCredentials() => _navigationService.NavigateTo("CredentialManagement");
    public void NavigateToWizard() => _navigationService.NavigateTo("AnalysisExportWizard");
    public void NavigateToBrowser() => _navigationService.NavigateTo("DataBrowser");

    // ── ICommandContextProvider implementation ──────────────────────────────

    public string ContextKey => "Backfill";

    private void ReviewDraft() => FocusDraft?.Invoke();

    public IReadOnlyList<CommandEntry> GetContextualCommands()
    {
        var commands = new List<CommandEntry>();

        commands.Add(new CommandEntry(
            "Review backfill request",
            "Return to the current symbols, dates and provider before starting",
            "Backfill",
            new RelayCommand(ReviewDraft),
            "Ctrl+B"));

        if (HasLocalRequest)
        {
            commands.Add(new CommandEntry(
                PauseButtonContent,
                "Toggle progress updates while the host continues the request",
                "Backfill",
                new RelayCommand(PauseOrResumeBackfill)));
            commands.Add(new CommandEntry(
                "Stop waiting for backfill",
                "Stop waiting for the backfill and check host coverage before resuming",
                "Backfill",
                new RelayCommand(CancelBackfill)));
        }

        // View status command
        var viewStatusCommand = new RelayCommand(() =>
        {
            _notificationService.ShowNotification(
                "Backfill Status",
                BackfillStatusText,
                NotificationType.Info);
        });
        commands.Add(new CommandEntry(
            "View Backfill Status",
            "Display current backfill job status and progress",
            "Backfill",
            viewStatusCommand));

        // View backfill schedule command
        var scheduleCommand = new RelayCommand(() =>
            _navigationService.NavigateTo("Schedules"));
        commands.Add(new CommandEntry(
            "View Backfill Schedule",
            "Review scheduled jobs",
            "Backfill",
            scheduleCommand));

        return commands.AsReadOnly();
    }

    public void OnActivated()
    {
        var paletteService = _commandPaletteService;
        paletteService.RegisterContextualProvider(ContextKey, GetContextualCommands);
        paletteService.SetActiveContext(ContextKey);
    }

    public void OnDeactivated()
    {
        var paletteService = _commandPaletteService;
        paletteService.ClearActiveContext();
        paletteService.UnregisterContextualProvider(ContextKey);
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        Deactivate();
    }

    private static void CancelAndDispose(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The token source was already disposed; nothing to cancel.
            global::Meridian.Wpf.Services.LoggingService.Instance.LogDebug(
                "Ignored cancel on already-disposed token source.",
                ("view", nameof(BackfillViewModel)));
        }

        cts.Dispose();
    }

    public readonly record struct BackfillStartRequest(
        string[] Symbols,
        string Provider,
        DateTime FromDate,
        DateTime ToDate,
        string Granularity);

    public readonly record struct BackfillStartSetupState(
        bool CanStart,
        string ReadinessTitle,
        string ReadinessDetail,
        string ScopeText,
        string SymbolCountText,
        string SymbolsValidationError,
        bool IsSymbolsValidationErrorVisible,
        string FromDateValidationError,
        bool IsFromDateValidationErrorVisible,
        string ToDateValidationError,
        bool IsToDateValidationErrorVisible);
}
