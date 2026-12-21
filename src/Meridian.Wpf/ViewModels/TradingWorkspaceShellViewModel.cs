using Meridian.Contracts.Workstation;
using Meridian.Wpf.Copy;
using Meridian.Wpf.Models;
using Meridian.Wpf.Services;
using Meridian.Wpf.Workstation.Models;
using ExecutionSafetyReceipt = Meridian.Ui.Services.ExecutionSafetyReceipt;
using WpfLoggingService = Meridian.Wpf.Services.LoggingService;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// Loads trading workspace summaries for the active fund, paper and live runs, and portfolio metrics.
/// </summary>
public sealed class TradingWorkspaceShellViewModel : WorkspaceShellViewModelBase
{
    private readonly TradingWorkspaceShellPresentationService? _presentationService;
    private readonly TradingSafetyCommandService? _safetyCommands;
    private bool _isStarted;
    private bool _isLoading;
    private bool _hasError;
    private string _errorMessage = string.Empty;
    private string _activeFundText = WorkspaceCopyCatalog.Scope.AllAuthorized;
    private string _activeFundDetailText = "Runs, allocations, and accounting status narrow to an operating context once one is selected.";
    private string _paperRunsText = "-";
    private string _liveRunsText = "-";
    private string _totalEquityText = "-";
    private string _drawdownText = "-";
    private string _positionLimitText = "-";
    private string _orderRateText = "-";
    private string _capitalCashText = "-";
    private string _capitalGrossExposureText = "-";
    private string _capitalNetExposureText = "-";
    private string _capitalFinancingText = "-";
    private string _capitalControlsDetailText = "Select an operating context to unlock capital, financing, and reconciliation posture.";
    private string _tradingActiveRunText = "No active trading run";
    private string _tradingActiveRunMetaText = "Use Strategy to promote a run, or open a live/paper panel below.";
    private string _watchlistStatusText = "Watchlists and active strategies populate once paper or live runs are started.";
    private string _marketCoreText = "Live data, order book, portfolio, and accounting consequences are ready to dock below.";
    private string _riskRailText = "Risk, reconciliation, and audit surfaces become specific once an active run is selected.";
    private string _deskActionStatusText = "Desk actions update here after Stop or Cancel All reports what the execution service did.";
    private ExecutionSafetyReceipt? _safetyReceipt;
    private (string? Context, string? Account, string? Fund)? _receiptScope;
    private long _safetyRevision;
    private long? _pendingStop;
    private long? _pendingCancel;
    private string _tradingStatusSummaryText = TradingWorkspaceShellPresentationDefaults.StatusCard.SummaryText;
    private string _tradingStatusBadgeText = TradingWorkspaceShellPresentationDefaults.StatusCard.BadgeText;
    private TradingWorkspaceStatusTone _tradingStatusBadgeTone = TradingWorkspaceShellPresentationDefaults.StatusCard.BadgeTone;
    private string _promotionStatusLabelText = TradingWorkspaceShellPresentationDefaults.StatusCard.PromotionStatus.Label;
    private string _promotionStatusDetailText = TradingWorkspaceShellPresentationDefaults.StatusCard.PromotionStatus.Detail;
    private TradingWorkspaceStatusTone _promotionStatusTone = TradingWorkspaceShellPresentationDefaults.StatusCard.PromotionStatus.Tone;
    private string _auditStatusLabelText = TradingWorkspaceShellPresentationDefaults.StatusCard.AuditStatus.Label;
    private string _auditStatusDetailText = TradingWorkspaceShellPresentationDefaults.StatusCard.AuditStatus.Detail;
    private TradingWorkspaceStatusTone _auditStatusTone = TradingWorkspaceShellPresentationDefaults.StatusCard.AuditStatus.Tone;
    private string _validationStatusLabelText = TradingWorkspaceShellPresentationDefaults.StatusCard.ValidationStatus.Label;
    private string _validationStatusDetailText = TradingWorkspaceShellPresentationDefaults.StatusCard.ValidationStatus.Detail;
    private TradingWorkspaceStatusTone _validationStatusTone = TradingWorkspaceShellPresentationDefaults.StatusCard.ValidationStatus.Tone;
    private string _tradingWorkflowTargetText = "Target page: TradingShell";
    private string _tradingWorkflowPrimaryButtonText = "Choose Context";
    private string _tradingHeroFocusText = TradingWorkspaceShellPresentationDefaults.DeskHero.FocusLabel;
    private string _tradingHeroSummaryText = TradingWorkspaceShellPresentationDefaults.DeskHero.Summary;
    private string _tradingHeroDetailText = TradingWorkspaceShellPresentationDefaults.DeskHero.Detail;
    private string _tradingHeroBadgeText = TradingWorkspaceShellPresentationDefaults.DeskHero.BadgeText;
    private TradingWorkspaceStatusTone _tradingHeroBadgeTone = TradingWorkspaceShellPresentationDefaults.DeskHero.BadgeTone;
    private string _tradingHeroHandoffTitleText = TradingWorkspaceShellPresentationDefaults.DeskHero.HandoffTitle;
    private string _tradingHeroHandoffDetailText = TradingWorkspaceShellPresentationDefaults.DeskHero.HandoffDetail;
    private string _tradingHeroPrimaryActionText = TradingWorkspaceShellPresentationDefaults.DeskHero.PrimaryActionLabel;
    private string _tradingHeroSecondaryActionText = TradingWorkspaceShellPresentationDefaults.DeskHero.SecondaryActionLabel;
    private string _tradingHeroTargetText = TradingWorkspaceShellPresentationDefaults.DeskHero.TargetLabel;
    private Visibility _tradingHeroSecondaryActionVisibility = Visibility.Visible;
    private IReadOnlyList<TradingActivePositionItem> _activePositions = Array.Empty<TradingActivePositionItem>();
    private WorkstationTableModel<TradingActivePositionItem> _activePositionsTable =
        BuildActivePositionsTable(Array.Empty<TradingActivePositionItem>());
    private TradingActivePositionItem? _selectedActivePosition;
    private Visibility _noPositionsVisibility = Visibility.Collapsed;
    private ActiveRunContext? _activeRunContext;
    private WorkflowNextAction? _currentWorkflowAction;
    private string _heroPrimaryActionId = TradingWorkspaceShellPresentationDefaults.DeskHero.PrimaryActionId;
    private string _heroSecondaryActionId = TradingWorkspaceShellPresentationDefaults.DeskHero.SecondaryActionId;

    public TradingWorkspaceShellViewModel(
        TradingWorkspaceShellPresentationService? presentationService = null,
        TradingSafetyCommandService? safetyCommands = null,
        PaperSessionReconciliationViewModel? paperReconciliation = null)
        : base(ShellNavigationCatalog.GetWorkspaceShell("trading")!)
    {
        _presentationService = presentationService;
        _safetyCommands = safetyCommands;
        PaperReconciliation = paperReconciliation;
        CommandGroup = TradingWorkspaceShellPresentationService.BuildCommandGroup();
        ReviewWorkingOrdersCommand = new RelayCommand(() =>
        {
            if (!TryOpenVerificationPane("WorkingOrders") && SafetyReceipt is { } current)
                SafetyReceipt = WithPaneWarning(current);
        });
    }

    public event EventHandler? RefreshRequested;

    internal event EventHandler<TradingWorkspaceShellActionRequest>? ActionRequested;

    public bool IsLoading
    {
        get => _isLoading;
        private set => SetProperty(ref _isLoading, value);
    }

    public bool HasError
    {
        get => _hasError;
        private set => SetProperty(ref _hasError, value);
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        private set => SetProperty(ref _errorMessage, value);
    }

    public string ActiveFundText
    {
        get => _activeFundText;
        private set => SetProperty(ref _activeFundText, value);
    }

    public string ActiveFundDetailText
    {
        get => _activeFundDetailText;
        private set => SetProperty(ref _activeFundDetailText, value);
    }

    public string PaperRunsText
    {
        get => _paperRunsText;
        private set => SetProperty(ref _paperRunsText, value);
    }

    public string LiveRunsText
    {
        get => _liveRunsText;
        private set => SetProperty(ref _liveRunsText, value);
    }

    public string TotalEquityText
    {
        get => _totalEquityText;
        private set => SetProperty(ref _totalEquityText, value);
    }

    public string DrawdownText
    {
        get => _drawdownText;
        private set => SetProperty(ref _drawdownText, value);
    }

    public string PositionLimitText
    {
        get => _positionLimitText;
        private set => SetProperty(ref _positionLimitText, value);
    }

    public string OrderRateText
    {
        get => _orderRateText;
        private set => SetProperty(ref _orderRateText, value);
    }

    public string CapitalCashText
    {
        get => _capitalCashText;
        private set => SetProperty(ref _capitalCashText, value);
    }

    public string CapitalGrossExposureText
    {
        get => _capitalGrossExposureText;
        private set => SetProperty(ref _capitalGrossExposureText, value);
    }

    public string CapitalNetExposureText
    {
        get => _capitalNetExposureText;
        private set => SetProperty(ref _capitalNetExposureText, value);
    }

    public string CapitalFinancingText
    {
        get => _capitalFinancingText;
        private set => SetProperty(ref _capitalFinancingText, value);
    }

    public string CapitalControlsDetailText
    {
        get => _capitalControlsDetailText;
        private set => SetProperty(ref _capitalControlsDetailText, value);
    }

    public string TradingActiveRunText
    {
        get => _tradingActiveRunText;
        private set => SetProperty(ref _tradingActiveRunText, value);
    }

    public string TradingActiveRunMetaText
    {
        get => _tradingActiveRunMetaText;
        private set => SetProperty(ref _tradingActiveRunMetaText, value);
    }

    public string WatchlistStatusText
    {
        get => _watchlistStatusText;
        private set => SetProperty(ref _watchlistStatusText, value);
    }

    public string MarketCoreText
    {
        get => _marketCoreText;
        private set => SetProperty(ref _marketCoreText, value);
    }

    public string RiskRailText
    {
        get => _riskRailText;
        private set => SetProperty(ref _riskRailText, value);
    }

    public string DeskActionStatusText
    {
        get => SafetyReceipt?.Message ?? _deskActionStatusText;
        private set
        {
            if (SetProperty(ref _deskActionStatusText, value))
                RaisePropertyChanged(nameof(DeskReadinessStatusText));
        }
    }

    public string DeskReadinessStatusText => _deskActionStatusText;

    public IRelayCommand ReviewWorkingOrdersCommand { get; }

    public ExecutionSafetyReceipt? SafetyReceipt
    {
        get => _safetyReceipt;
        private set
        {
            if (!SetProperty(ref _safetyReceipt, value))
                return;
            RaisePropertyChanged(nameof(SafetyReceiptVisibility));
            RaisePropertyChanged(nameof(DeskActionStatusText));
        }
    }

    public Visibility SafetyReceiptVisibility => SafetyReceipt is null ? Visibility.Collapsed : Visibility.Visible;

    private bool IsReceiptScopeCurrent => _presentationService is null ||
        (_presentationService.CanInspectSafetyReceipt && _receiptScope is { } scope && scope == _presentationService.SafetyDisplayScope);

    public string TradingStatusSummaryText
    {
        get => _tradingStatusSummaryText;
        private set => SetProperty(ref _tradingStatusSummaryText, value);
    }

    public string TradingStatusBadgeText
    {
        get => _tradingStatusBadgeText;
        private set => SetProperty(ref _tradingStatusBadgeText, value);
    }

    public TradingWorkspaceStatusTone TradingStatusBadgeTone
    {
        get => _tradingStatusBadgeTone;
        private set => SetProperty(ref _tradingStatusBadgeTone, value);
    }

    public string PromotionStatusLabelText
    {
        get => _promotionStatusLabelText;
        private set => SetProperty(ref _promotionStatusLabelText, value);
    }

    public string PromotionStatusDetailText
    {
        get => _promotionStatusDetailText;
        private set => SetProperty(ref _promotionStatusDetailText, value);
    }

    public TradingWorkspaceStatusTone PromotionStatusTone
    {
        get => _promotionStatusTone;
        private set => SetProperty(ref _promotionStatusTone, value);
    }

    public string AuditStatusLabelText
    {
        get => _auditStatusLabelText;
        private set => SetProperty(ref _auditStatusLabelText, value);
    }

    public string AuditStatusDetailText
    {
        get => _auditStatusDetailText;
        private set => SetProperty(ref _auditStatusDetailText, value);
    }

    public TradingWorkspaceStatusTone AuditStatusTone
    {
        get => _auditStatusTone;
        private set => SetProperty(ref _auditStatusTone, value);
    }

    public string ValidationStatusLabelText
    {
        get => _validationStatusLabelText;
        private set => SetProperty(ref _validationStatusLabelText, value);
    }

    public string ValidationStatusDetailText
    {
        get => _validationStatusDetailText;
        private set => SetProperty(ref _validationStatusDetailText, value);
    }

    public TradingWorkspaceStatusTone ValidationStatusTone
    {
        get => _validationStatusTone;
        private set => SetProperty(ref _validationStatusTone, value);
    }

    public string TradingWorkflowTargetText
    {
        get => _tradingWorkflowTargetText;
        private set => SetProperty(ref _tradingWorkflowTargetText, value);
    }

    public string TradingWorkflowPrimaryButtonText
    {
        get => _tradingWorkflowPrimaryButtonText;
        private set => SetProperty(ref _tradingWorkflowPrimaryButtonText, value);
    }

    public string TradingHeroFocusText
    {
        get => _tradingHeroFocusText;
        private set => SetProperty(ref _tradingHeroFocusText, value);
    }

    public string TradingHeroSummaryText
    {
        get => _tradingHeroSummaryText;
        private set => SetProperty(ref _tradingHeroSummaryText, value);
    }

    public string TradingHeroDetailText
    {
        get => _tradingHeroDetailText;
        private set => SetProperty(ref _tradingHeroDetailText, value);
    }

    public string TradingHeroBadgeText
    {
        get => _tradingHeroBadgeText;
        private set => SetProperty(ref _tradingHeroBadgeText, value);
    }

    public TradingWorkspaceStatusTone TradingHeroBadgeTone
    {
        get => _tradingHeroBadgeTone;
        private set => SetProperty(ref _tradingHeroBadgeTone, value);
    }

    public string TradingHeroHandoffTitleText
    {
        get => _tradingHeroHandoffTitleText;
        private set => SetProperty(ref _tradingHeroHandoffTitleText, value);
    }

    public string TradingHeroHandoffDetailText
    {
        get => _tradingHeroHandoffDetailText;
        private set => SetProperty(ref _tradingHeroHandoffDetailText, value);
    }

    public string TradingHeroPrimaryActionText
    {
        get => _tradingHeroPrimaryActionText;
        private set => SetProperty(ref _tradingHeroPrimaryActionText, value);
    }

    public string TradingHeroSecondaryActionText
    {
        get => _tradingHeroSecondaryActionText;
        private set => SetProperty(ref _tradingHeroSecondaryActionText, value);
    }

    public Visibility TradingHeroSecondaryActionVisibility
    {
        get => _tradingHeroSecondaryActionVisibility;
        private set => SetProperty(ref _tradingHeroSecondaryActionVisibility, value);
    }

    public string TradingHeroTargetText
    {
        get => _tradingHeroTargetText;
        private set => SetProperty(ref _tradingHeroTargetText, value);
    }

    public IReadOnlyList<TradingActivePositionItem> ActivePositions
    {
        get => _activePositions;
        private set => SetProperty(ref _activePositions, value);
    }

    public WorkstationTableModel<TradingActivePositionItem> ActivePositionsTable
    {
        get => _activePositionsTable;
        private set => SetProperty(ref _activePositionsTable, value);
    }

    public TradingActivePositionItem? SelectedActivePosition
    {
        get => _selectedActivePosition;
        set
        {
            if (!SetProperty(ref _selectedActivePosition, value))
            {
                return;
            }

            RaisePropertyChanged(nameof(SelectedActivePositionTitle));
            RaisePropertyChanged(nameof(SelectedActivePositionDetail));
            RaisePropertyChanged(nameof(SelectedActivePositionPnlText));
            RaisePropertyChanged(nameof(SelectedActivePositionModeText));
            RaisePropertyChanged(nameof(SelectedActivePositionEvidenceText));
            RaisePropertyChanged(nameof(SelectedActivePositionActionDetail));
            RaisePropertyChanged(nameof(HasSelectedActivePosition));
            RaisePropertyChanged(nameof(SelectedActivePositionVisibility));
            RaisePropertyChanged(nameof(NoSelectedActivePositionVisibility));
        }
    }

    public Visibility NoPositionsVisibility
    {
        get => _noPositionsVisibility;
        private set => SetProperty(ref _noPositionsVisibility, value);
    }

    public string SelectedActivePositionTitle => SelectedActivePosition is null
        ? "No position selected"
        : $"{SelectedActivePosition.Symbol} | {SelectedActivePosition.QuantityLabel}";

    public string SelectedActivePositionDetail => SelectedActivePosition is null
        ? "Select an active position row to inspect strategy, mode, P&L, and next desk actions."
        : $"{SelectedActivePosition.StrategyName} is open in {SelectedActivePosition.ModeLabel} mode. {SelectedActivePosition.Mark.Label}: {SelectedActivePosition.Mark.Reason} Observed {SelectedActivePosition.Mark.ObservedOn}; age {SelectedActivePosition.Mark.Age}; valuation {SelectedActivePosition.Mark.ValuationDate}; policy {SelectedActivePosition.Mark.PolicyVersion}.";

    public string SelectedActivePositionPnlText => SelectedActivePosition is null
        ? "P&L unavailable."
        : $"Unrealized {SelectedActivePosition.UnrealizedPnlFormatted}; realized {SelectedActivePosition.RealizedPnlFormatted}.";

    public string SelectedActivePositionModeText => SelectedActivePosition is null
        ? "Mode unavailable."
        : $"Mode: {SelectedActivePosition.ModeLabel}";

    public string SelectedActivePositionEvidenceText => SelectedActivePosition is null
        ? SelectedActivePositionDetail
        : $"{SelectedActivePositionDetail} {SelectedActivePositionPnlText}";

    public string SelectedActivePositionActionDetail => SelectedActivePosition is null
        ? "Select an active position before taking desk actions."
        : $"{SelectedActivePositionModeText}. Review linked orders, constraints, and promotion evidence before desk action.";

    public bool HasSelectedActivePosition => SelectedActivePosition is not null;

    public Visibility SelectedActivePositionVisibility => SelectedActivePosition is null
        ? Visibility.Collapsed
        : Visibility.Visible;

    public Visibility NoSelectedActivePositionVisibility => SelectedActivePosition is null
        ? Visibility.Visible
        : Visibility.Collapsed;

    internal ActiveRunContext? ActiveRunContext => _activeRunContext;

    internal WorkflowNextAction? CurrentWorkflowAction => _currentWorkflowAction;

    public PaperSessionReconciliationViewModel? PaperReconciliation { get; }

    public async Task StartAsync()
    {
        if (_isStarted)
        {
            return;
        }

        _isStarted = true;
        if (_safetyCommands is not null)
            _safetyCommands.ServiceUrlChanged += OnSafetyScopeChanged;
        if (_presentationService is not null)
        {
            _presentationService.PresentationInvalidated += OnPresentationInvalidated;
            _presentationService.SafetyScopeChanged += OnSafetyScopeChanged;
            _presentationService.Start();
        }

        await RefreshAsync().ConfigureAwait(true);
    }

    public void Stop()
    {
        ClearSafetyReceipt();
        if (!_isStarted)
        {
            return;
        }

        _isStarted = false;
        if (_safetyCommands is not null)
            _safetyCommands.ServiceUrlChanged -= OnSafetyScopeChanged;
        PaperReconciliation?.Clear();
        if (_presentationService is not null)
        {
            _presentationService.PresentationInvalidated -= OnPresentationInvalidated;
            _presentationService.SafetyScopeChanged -= OnSafetyScopeChanged;
            _presentationService.Stop();
        }
    }

    public async Task RefreshAsync()
    {
        if (SafetyReceipt is not null && !IsReceiptScopeCurrent)
            ClearSafetyReceipt();

        if (_presentationService is null)
        {
            ApplyState(new TradingWorkspaceShellPresentationState
            {
                CommandGroup = TradingWorkspaceShellPresentationService.BuildCommandGroup()
            });
            return;
        }

        IsLoading = true;
        HasError = false;
        ErrorMessage = string.Empty;

        try
        {
            ApplyState(await _presentationService.BuildAsync().ConfigureAwait(true));
        }
        catch (Exception ex)
        {
            WpfLoggingService.Instance.LogError("[TradingWorkspaceShell] Refresh failed: {Error}", ex,
                ("Error", ex.Message));
            HasError = true;
            ErrorMessage = ex.Message;
            ApplyState(_presentationService.BuildDegradedState());
        }
        finally
        {
            IsLoading = false;
        }
    }

    public void ExecuteCommandAction(string actionId)
        => _ = ExecuteCommandActionAsync(actionId);

    internal async Task ExecuteCommandActionAsync(string actionId)
    {
        if (!TradingSafetyCommandService.IsSafetyCommand(actionId))
        {
            RaiseActionRequest(TradingWorkspaceShellPresentationService.CreateActionRequest(actionId, _activeRunContext));
            return;
        }

        // Stop must remain available during Cancel All. Do not repeat either command or
        // replace a pending halt with a cancellation that cannot confirm the breaker.
        if (_pendingStop.HasValue || (actionId == "CancelAll" && _pendingCancel.HasValue))
            return;

        var revision = ++_safetyRevision;
        if (actionId == "Stop")
            _pendingStop = revision;
        else
            _pendingCancel = revision;
        _receiptScope = _presentationService?.SafetyDisplayScope;
        var label = actionId == "Stop" ? "Stop" : "Cancel All";
        var pending = $"{label} · Awaiting the execution service.";
        SafetyReceipt = new(false, pending, pending,
            "Orders may still fill. This desk ignores repeat clicks while awaiting confirmation.");

        var safetyCommands = _safetyCommands ?? new TradingSafetyCommandService();
        SafetyCommandOutcome outcome;
        var paneOpened = false;
        try
        {
            // The dock only displays a verification view. It must not delay or prevent
            // dispatch, or turn an independently returned verdict into a failure.
            var command = safetyCommands.ExecuteAsync(actionId);
            paneOpened = TryOpenVerificationPane(actionId);
            outcome = await command.ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            WpfLoggingService.Instance.LogError("[TradingWorkspaceShell] {Action} outcome unknown after {Failure}.", null,
                ("Action", actionId), ("Failure", ex.GetType().Name));
            outcome = SafetyCommandOutcome.Failed(label);
        }
        finally
        {
            if (_pendingStop == revision)
                _pendingStop = null;
            if (_pendingCancel == revision)
                _pendingCancel = null;
        }

        // A late reply belongs to its original operator, context and request. A shell
        // refresh may update readiness, but it cannot certify or replace this receipt.
        if (revision != _safetyRevision)
            return;
        if (!IsReceiptScopeCurrent)
        {
            ClearSafetyReceipt();
            DeskActionStatusText = "Receipt unavailable in this context. Verify order status and execution controls.";
            return;
        }

        var receipt = outcome.Receipt ?? new ExecutionSafetyReceipt(outcome.Succeeded, outcome.Message, outcome.Message,
            $"{label} · No structured receipt was returned.");
        SafetyReceipt = paneOpened ? receipt : WithPaneWarning(receipt);
    }

    private bool TryOpenVerificationPane(string actionId)
    {
        try
        {
            RaiseActionRequest(TradingWorkspaceShellPresentationService.CreateActionRequest(actionId, _activeRunContext));
            return true;
        }
        catch (Exception ex)
        {
            WpfLoggingService.Instance.LogError("Could not open the {Action} verification pane after {Failure}.", null,
                ("Action", actionId), ("Failure", ex.GetType().Name));
            return false;
        }
    }

    private static ExecutionSafetyReceipt WithPaneWarning(ExecutionSafetyReceipt receipt)
    {
        const string warning = "The verification pane could not open. Check the affected account in Web Trading and verify at the broker.";
        return receipt.Details.StartsWith(warning, StringComparison.Ordinal)
            ? receipt
            : receipt with { Details = $"{warning}{Environment.NewLine}{receipt.Details}" };
    }

    private void OnSafetyScopeChanged(object? sender, EventArgs e)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            dispatcher.Invoke(ClearSafetyReceipt);
        else
            ClearSafetyReceipt();
    }

    private void ClearSafetyReceipt()
    {
        _safetyRevision++;
        _pendingStop = null;
        _pendingCancel = null;
        _receiptScope = null;
        SafetyReceipt = null;
    }

    public void ExecuteHeroPrimaryAction()
        => RaiseActionRequest(TradingWorkspaceShellPresentationService.CreateActionRequest(_heroPrimaryActionId, _activeRunContext));

    public void ExecuteHeroSecondaryAction()
        => RaiseActionRequest(TradingWorkspaceShellPresentationService.CreateActionRequest(_heroSecondaryActionId, _activeRunContext));

    public void ExecuteWorkflowNextAction()
        => RaiseActionRequest(TradingWorkspaceShellPresentationService.CreateWorkflowActionRequest(_currentWorkflowAction, _activeRunContext));

    private void ApplyState(TradingWorkspaceShellPresentationState state)
    {
        ActiveFundText = state.ActiveFundText;
        ActiveFundDetailText = state.ActiveFundDetailText;
        PaperRunsText = state.PaperRunsText;
        LiveRunsText = state.LiveRunsText;
        TotalEquityText = state.TotalEquityText;
        DrawdownText = state.DrawdownText;
        PositionLimitText = state.PositionLimitText;
        OrderRateText = state.OrderRateText;
        CapitalCashText = state.CapitalCashText;
        CapitalGrossExposureText = state.CapitalGrossExposureText;
        CapitalNetExposureText = state.CapitalNetExposureText;
        CapitalFinancingText = state.CapitalFinancingText;
        CapitalControlsDetailText = state.CapitalControlsDetailText;
        TradingActiveRunText = state.TradingActiveRunText;
        TradingActiveRunMetaText = state.TradingActiveRunMetaText;
        WatchlistStatusText = state.WatchlistStatusText;
        MarketCoreText = state.MarketCoreText;
        RiskRailText = state.RiskRailText;
        DeskActionStatusText = state.DeskActionStatusText;
        var previousSelection = SelectedActivePosition;
        ActivePositions = state.ActivePositions;
        ActivePositionsTable = BuildActivePositionsTable(state.ActivePositions);
        RestoreSelectedActivePosition(previousSelection, state.ActivePositions);
        NoPositionsVisibility = state.ActivePositions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShellContext = state.ShellContext;
        CommandGroup = state.CommandGroup;
        _activeRunContext = state.ActiveRunContext;
        _currentWorkflowAction = state.WorkflowNextAction;

        ApplyStatusCard(state.StatusCard);
        ApplyDeskHero(state.DeskHero);
    }

    internal static WorkstationTableModel<TradingActivePositionItem> BuildActivePositionsTable(
        IReadOnlyList<TradingActivePositionItem> rows)
        => new(
            rows,
            [
                new("Symbol", nameof(TradingActivePositionItem.Symbol), 86),
                new("Mark readiness", "Mark.Label", 125),
                new("Observed on", "Mark.ObservedOn", 110),
                new("Mark age", "Mark.Age", 90),
                new("Strategy", nameof(TradingActivePositionItem.StrategyName), 180),
                new("Qty", nameof(TradingActivePositionItem.QuantityLabel), 86),
                new("Unrealized", nameof(TradingActivePositionItem.UnrealizedPnlFormatted), 110),
                new("Realized", nameof(TradingActivePositionItem.RealizedPnlFormatted), 100),
                new("Mode", nameof(TradingActivePositionItem.ModeLabel), 80)
            ],
            "Active trading positions",
            "No active positions",
            "Start a paper/live run or switch context to populate active positions.");

    private void RestoreSelectedActivePosition(
        TradingActivePositionItem? previousSelection,
        IReadOnlyList<TradingActivePositionItem> positions)
    {
        if (positions.Count == 0)
        {
            SelectedActivePosition = null;
            return;
        }

        SelectedActivePosition = previousSelection is null
            ? positions[0]
            : positions.FirstOrDefault(position =>
                string.Equals(position.Symbol, previousSelection.Symbol, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(position.StrategyName, previousSelection.StrategyName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(position.ModeLabel, previousSelection.ModeLabel, StringComparison.OrdinalIgnoreCase)) ?? positions[0];
    }

    private void ApplyStatusCard(TradingStatusCardPresentation presentation)
    {
        TradingStatusSummaryText = presentation.SummaryText;
        TradingStatusBadgeText = presentation.BadgeText;
        TradingStatusBadgeTone = presentation.BadgeTone;
        PromotionStatusLabelText = presentation.PromotionStatus.Label;
        PromotionStatusDetailText = presentation.PromotionStatus.Detail;
        PromotionStatusTone = presentation.PromotionStatus.Tone;
        AuditStatusLabelText = presentation.AuditStatus.Label;
        AuditStatusDetailText = presentation.AuditStatus.Detail;
        AuditStatusTone = presentation.AuditStatus.Tone;
        ValidationStatusLabelText = presentation.ValidationStatus.Label;
        ValidationStatusDetailText = presentation.ValidationStatus.Detail;
        ValidationStatusTone = presentation.ValidationStatus.Tone;
        TradingWorkflowTargetText = _currentWorkflowAction is null
            ? "Target page: TradingShell"
            : $"Target page: {_currentWorkflowAction.TargetPageTag}";
        TradingWorkflowPrimaryButtonText = _currentWorkflowAction?.Label ?? "Choose Context";
    }

    private void ApplyDeskHero(TradingDeskHeroState hero)
    {
        TradingHeroFocusText = hero.FocusLabel;
        TradingHeroSummaryText = hero.Summary;
        TradingHeroDetailText = hero.Detail;
        TradingHeroBadgeText = hero.BadgeText;
        TradingHeroBadgeTone = hero.BadgeTone;
        TradingHeroHandoffTitleText = hero.HandoffTitle;
        TradingHeroHandoffDetailText = hero.HandoffDetail;
        TradingHeroPrimaryActionText = hero.PrimaryActionLabel;
        TradingHeroSecondaryActionText = hero.SecondaryActionLabel;
        TradingHeroTargetText = hero.TargetLabel;
        TradingHeroSecondaryActionVisibility = string.IsNullOrWhiteSpace(hero.SecondaryActionLabel)
            ? Visibility.Collapsed
            : Visibility.Visible;
        _heroPrimaryActionId = hero.PrimaryActionId;
        _heroSecondaryActionId = hero.SecondaryActionId;
    }

    private void RaiseActionRequest(TradingWorkspaceShellActionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ActionId))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(request.StatusMessage))
        {
            DeskActionStatusText = request.StatusMessage;
        }

        ActionRequested?.Invoke(this, request);
    }

    private void OnPresentationInvalidated(object? sender, EventArgs e)
        => RefreshRequested?.Invoke(this, EventArgs.Empty);
}
