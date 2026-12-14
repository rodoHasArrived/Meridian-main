using Meridian.Contracts.Api;
using Meridian.Contracts.Configuration;
using Meridian.Ui.Services.Services;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// Read-only desktop view of <c>GET /api/config/effective</c>: the values the host resolves, where each
/// came from, what an override replaced, and when a change applies. Shares its projection with the
/// browser through <see cref="EffectiveConfigurationPresentation"/>.
/// </summary>
public sealed class EffectiveConfigurationViewModel : BindableBase
{
    public const string LoadingText = "Loading effective configuration…";
    public const string DeniedText = "Viewing effective configuration requires the ViewConfig permission.";
    public const string UnavailableText =
        "Effective configuration is unavailable. The saved file or an environment override may be invalid.";

    private readonly Func<CancellationToken, Task<ApiResponse<EffectiveConfigurationResponseDto>>> _loadConfiguration;
    private readonly Func<CancellationToken, Task<ConfigurationChangeStatus?>> _loadChanges;
    private EffectiveConfigurationResponseDto? _response;
    private IReadOnlyCollection<string> _pendingPaths = [];
    private int _version;
    private string _searchText = string.Empty;
    private string _statusText = "Effective configuration not loaded.";
    private string _summaryText = string.Empty;
    private bool _isBusy;
    private bool _canRetry;
    private bool _hasRows;

    public EffectiveConfigurationViewModel(
        Func<CancellationToken, Task<ApiResponse<EffectiveConfigurationResponseDto>>> loadConfiguration,
        Func<CancellationToken, Task<ConfigurationChangeStatus?>> loadChanges)
    {
        _loadConfiguration = loadConfiguration ?? throw new ArgumentNullException(nameof(loadConfiguration));
        _loadChanges = loadChanges ?? throw new ArgumentNullException(nameof(loadChanges));
    }

    public ObservableCollection<EffectiveConfigurationRow> Rows { get; } = [];

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value ?? string.Empty))
                ApplyFilter();
        }
    }

    /// <summary>Loading, permission, failure, or no-match message; empty while rows are shown.</summary>
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public string SummaryText { get => _summaryText; private set => SetProperty(ref _summaryText, value); }
    public bool IsBusy { get => _isBusy; private set => SetProperty(ref _isBusy, value); }
    public bool CanRetry { get => _canRetry; private set => SetProperty(ref _canRetry, value); }
    public bool HasRows { get => _hasRows; private set => SetProperty(ref _hasRows, value); }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        var version = Interlocked.Increment(ref _version);
        IsBusy = true;
        CanRetry = false;
        if (_response is null)
            StatusText = LoadingText;

        try
        {
            // Pending status is supplementary: if it cannot be read, resolved values are still shown.
            var changesTask = ReadPendingPathsAsync(ct);
            var response = await _loadConfiguration(ct);
            var pending = await changesTask;
            ct.ThrowIfCancellationRequested();
            if (version != _version)
                return;

            if (response.Success && response.Data is not null)
            {
                _response = response.Data;
                _pendingPaths = pending;
                ApplyFilter();
                return;
            }

            ShowFailure(response.StatusCode is 401 or 403);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception)
        {
            if (version == _version)
                ShowFailure(denied: false);
        }
        finally
        {
            if (version == _version)
                IsBusy = false;
        }
    }

    public void CancelPending()
    {
        Interlocked.Increment(ref _version);
        IsBusy = false;
    }

    private async Task<IReadOnlyCollection<string>> ReadPendingPathsAsync(CancellationToken ct)
    {
        try
        {
            var status = await _loadChanges(ct);
            return status?.PendingChanges.Select(change => change.Path).ToArray() ?? [];
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            return [];
        }
    }

    private void ShowFailure(bool denied)
    {
        _response = null;
        Rows.Clear();
        HasRows = false;
        SummaryText = string.Empty;
        StatusText = denied ? DeniedText : UnavailableText;
        CanRetry = !denied;
    }

    private void ApplyFilter()
    {
        if (_response is null)
            return;

        var rows = EffectiveConfigurationPresentation.BuildRows(_response, _pendingPaths, _searchText);
        Rows.Clear();
        foreach (var row in rows)
            Rows.Add(row);

        HasRows = rows.Count > 0;
        SummaryText = EffectiveConfigurationPresentation.Summary(_response, rows.Count);
        StatusText = rows.Count > 0 ? string.Empty : $"No settings match “{_searchText.Trim()}”.";
    }
}
