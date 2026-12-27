using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Services.Services.Trading;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// Desktop working orders with their origin, and the server's read-only preview of what pausing or
/// stopping a registered strategy would act on. Presentation lives in the shared
/// <see cref="TradingOversightWorkspace"/>. This page never sends pause or stop; those commands stay
/// in the browser trading screen, whose confirmation reads the same preview.
/// </summary>
public sealed class WorkingOrdersViewModel : BindableBase, IDisposable
{
    private readonly TradingOversightWorkspace? _workspace;
    private CancellationTokenSource _cts = new();
    private bool _isDisposed;
    private bool _hasLoaded;
    private bool _isBusy;
    private int _previewRevision;
    private string _ordersStatus;
    private string _manualOrderEntryText = string.Empty;
    private string _strategiesStatus = "Strategies have not been loaded.";
    private StrategyLifecycleStatus? _selectedStrategy;
    private string _previewHeadline = "Select a strategy and an action to preview.";
    private string _previewCommandText = string.Empty;
    private string _workingOrdersSummary = string.Empty;
    private string _approvalQueueSummary = string.Empty;
    private string _positionsSummary = string.Empty;
    private string _authorizationSummary = string.Empty;
    private string _previewWarningsText = string.Empty;

    public WorkingOrdersViewModel(IWorkstationTradingOversightApiClient? client = null)
    {
        _workspace = client is null ? null : new TradingOversightWorkspace(client);
        _ordersStatus = _workspace is null
            ? "The trading client is not registered in this session, so working orders cannot be shown."
            : "Working orders have not been loaded.";
        RefreshCommand = new AsyncRelayCommand(() => LoadAsync(_cts.Token), () => !IsBusy && _workspace is not null);
        PreviewPauseCommand = new AsyncRelayCommand(
            () => PreviewAsync(StrategyInterventionTokens.ActionPause, _cts.Token), () => CanPreview);
        PreviewStopCommand = new AsyncRelayCommand(
            () => PreviewAsync(StrategyInterventionTokens.ActionStop, _cts.Token), () => CanPreview);
    }

    public ObservableCollection<WorkingOrderRow> Orders { get; } = [];

    public ObservableCollection<StrategyLifecycleStatus> Strategies { get; } = [];

    public ObservableCollection<InterventionEffectRow> PreviewEffects { get; } = [];

    public ObservableCollection<InterventionOrderRow> PreviewOrders { get; } = [];

    public IAsyncRelayCommand RefreshCommand { get; }

    public IAsyncRelayCommand PreviewPauseCommand { get; }

    public IAsyncRelayCommand PreviewStopCommand { get; }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
                NotifyCommands();
        }
    }

    public bool CanPreview => !IsBusy && _workspace is not null && SelectedStrategy is not null;

    public string OrdersStatus { get => _ordersStatus; private set => SetProperty(ref _ordersStatus, value); }

    public string ManualOrderEntryText { get => _manualOrderEntryText; private set => SetProperty(ref _manualOrderEntryText, value); }

    public string StrategiesStatus { get => _strategiesStatus; private set => SetProperty(ref _strategiesStatus, value); }

    public StrategyLifecycleStatus? SelectedStrategy
    {
        get => _selectedStrategy;
        set
        {
            if (!SetProperty(ref _selectedStrategy, value))
                return;

            // A preview belongs to one strategy; never leave another strategy's effects on screen.
            _previewRevision++;
            ClearPreview(value is null ? "Select a strategy and an action to preview." : $"Preview pause or stop for {value.StrategyId}.");
            NotifyCommands();
        }
    }

    public string PreviewHeadline { get => _previewHeadline; private set => SetProperty(ref _previewHeadline, value); }

    public string PreviewCommandText { get => _previewCommandText; private set => SetProperty(ref _previewCommandText, value); }

    public string WorkingOrdersSummary { get => _workingOrdersSummary; private set => SetProperty(ref _workingOrdersSummary, value); }

    public string ApprovalQueueSummary { get => _approvalQueueSummary; private set => SetProperty(ref _approvalQueueSummary, value); }

    public string PositionsSummary { get => _positionsSummary; private set => SetProperty(ref _positionsSummary, value); }

    public string AuthorizationSummary { get => _authorizationSummary; private set => SetProperty(ref _authorizationSummary, value); }

    public string PreviewWarningsText { get => _previewWarningsText; private set => SetProperty(ref _previewWarningsText, value); }

    public void Activate()
    {
        if (_isDisposed || _hasLoaded || _workspace is null)
            return;

        _hasLoaded = true;
        _ = LoadAsync(_cts.Token);
    }

    public void Deactivate()
    {
        if (_isDisposed)
            return;

        var previous = _cts;
        _cts = new CancellationTokenSource();
        _hasLoaded = false;
        _previewRevision++;
        previous.Cancel();
        previous.Dispose();
        IsBusy = false;
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;

        _isDisposed = true;
        _cts.Cancel();
        _cts.Dispose();
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        if (_workspace is null || _isDisposed)
            return;

        IsBusy = true;
        try
        {
            await _workspace.LoadOrdersAsync(ct).ConfigureAwait(true);
            Replace(Orders, _workspace.Orders);
            OrdersStatus = _workspace.OrdersStatus;
            ManualOrderEntryText = _workspace.ManualOrderEntryText;

            var selected = SelectedStrategy?.StrategyId;
            await _workspace.LoadStrategiesAsync(ct).ConfigureAwait(true);
            Replace(Strategies, _workspace.Strategies);
            StrategiesStatus = _workspace.StrategiesStatus;
            SelectedStrategy = Strategies.FirstOrDefault(strategy =>
                string.Equals(strategy.StrategyId, selected, StringComparison.OrdinalIgnoreCase));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task PreviewAsync(string action, CancellationToken ct)
    {
        if (_workspace is null || SelectedStrategy is not { } strategy)
            return;

        var revision = ++_previewRevision;
        IsBusy = true;
        try
        {
            await _workspace.PreviewAsync(strategy.StrategyId, action, ct).ConfigureAwait(true);
            if (revision != _previewRevision)
                return;

            PreviewHeadline = _workspace.PreviewHeadline;
            PreviewCommandText = _workspace.PreviewCommandText;
            Replace(PreviewEffects, _workspace.PreviewEffects);
            Replace(PreviewOrders, _workspace.PreviewOrders);
            WorkingOrdersSummary = _workspace.WorkingOrdersSummary;
            ApprovalQueueSummary = _workspace.ApprovalQueueSummary;
            PositionsSummary = _workspace.PositionsSummary;
            AuthorizationSummary = _workspace.AuthorizationSummary;
            PreviewWarningsText = string.Join(Environment.NewLine, _workspace.PreviewWarnings);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ClearPreview(string headline)
    {
        PreviewHeadline = headline;
        PreviewCommandText = string.Empty;
        PreviewEffects.Clear();
        PreviewOrders.Clear();
        WorkingOrdersSummary = string.Empty;
        ApprovalQueueSummary = string.Empty;
        PositionsSummary = string.Empty;
        AuthorizationSummary = string.Empty;
        PreviewWarningsText = string.Empty;
    }

    private void NotifyCommands()
    {
        RaisePropertyChanged(nameof(CanPreview));
        RefreshCommand?.NotifyCanExecuteChanged();
        PreviewPauseCommand?.NotifyCanExecuteChanged();
        PreviewStopCommand?.NotifyCanExecuteChanged();
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> source)
    {
        target.Clear();
        foreach (var item in source)
            target.Add(item);
    }
}
