using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Api;
using Meridian.Execution.Services;
using Meridian.Ui.Services;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// Transaction cost analysis for the paper session selected in
/// <see cref="PaperSessionReconciliationViewModel"/>, read on demand from the server-computed
/// <see cref="SessionTcaReporter"/> result. Reading it changes nothing; a refused or missing report is
/// stated rather than rendered as zero cost, and a report for another session is refused.
/// </summary>
public sealed class PaperSessionTcaViewModel : BindableBase
{
    private readonly ApiClientService _api;
    private string? _sessionId;
    private PaperSessionTcaView? _view;
    private string _status = string.Empty;
    private string _error = string.Empty;

    public PaperSessionTcaViewModel(ApiClientService api)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        ReviewCommand = new AsyncRelayCommand(ReviewAsync, () => !string.IsNullOrWhiteSpace(SessionId));
        ReviewCommand.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(IAsyncRelayCommand.IsRunning))
                RaisePropertyChanged(nameof(ReviewButtonText));
        };
    }

    public IAsyncRelayCommand ReviewCommand { get; }

    /// <summary>The selected paper session. Changing it cancels a read in flight and clears the view.</summary>
    public string? SessionId
    {
        get => _sessionId;
        set
        {
            if (!SetProperty(ref _sessionId, value))
                return;
            ReviewCommand.Cancel();
            ReviewCommand.NotifyCanExecuteChanged();
            View = null;
            Status = string.Empty;
            Error = string.Empty;
        }
    }

    public PaperSessionTcaView? View
    {
        get => _view;
        private set
        {
            if (!SetProperty(ref _view, value))
                return;
            RaisePropertyChanged(nameof(ReviewButtonText));
            RaisePropertyChanged(nameof(EmptyVisibility));
            RaisePropertyChanged(nameof(ReportVisibility));
        }
    }

    /// <summary>Neutral state text: loading, or the "not available to you" answer for a 404.</summary>
    public string Status
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    /// <summary>A failed read, shown as an alert; never accompanied by figures.</summary>
    public string Error
    {
        get => _error;
        private set
        {
            if (SetProperty(ref _error, value))
                RaisePropertyChanged(nameof(ErrorVisibility));
        }
    }

    public string ReviewButtonText => ReviewCommand.IsRunning
        ? "Analysing transaction costs…"
        : View is null ? "Review transaction costs" : "Refresh transaction costs";

    public Visibility ErrorVisibility => string.IsNullOrEmpty(Error) ? Visibility.Collapsed : Visibility.Visible;

    public Visibility EmptyVisibility => View is { IsEmpty: true } ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ReportVisibility => View is { IsEmpty: false } ? Visibility.Visible : Visibility.Collapsed;

    private async Task ReviewAsync(CancellationToken ct)
    {
        if (SessionId is not { Length: > 0 } sessionId)
            return;
        Status = "Analysing transaction costs…";
        Error = string.Empty;
        try
        {
            var route = UiApiRoutes.WithParam(UiApiRoutes.ExecutionSessionTca, "sessionId", sessionId);
            var response = await _api.GetWithResponseAsync<SessionTcaReport>(route, ct);
            if (ct.IsCancellationRequested || !string.Equals(SessionId, sessionId, StringComparison.Ordinal))
                return;

            if (response.Success && response.Data is { } report)
            {
                if (!string.Equals(report.SessionId, sessionId, StringComparison.Ordinal))
                {
                    View = null;
                    Status = string.Empty;
                    Error = "The transaction cost report belongs to another paper session.";
                    return;
                }

                View = PaperSessionTcaPresentationBuilder.Build(report);
                Status = string.Empty;
                return;
            }

            View = null;
            if (response.StatusCode == 404)
            {
                Status = PaperSessionTcaPresentationBuilder.MissingText;
                return;
            }

            Status = string.Empty;
            Error = "The transaction cost analysis could not be read.";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
}
