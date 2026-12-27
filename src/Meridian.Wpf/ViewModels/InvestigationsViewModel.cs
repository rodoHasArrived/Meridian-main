using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Services;
using Meridian.Ui.Services.Services.Investigations;
using Meridian.Wpf.Workstation.Models;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// Settings → Investigations on the desktop. Reads the operator's investigations from the shared
/// <c>/api/workstation/operator/investigations</c> contract the browser workstation keeps them in,
/// with the host's change check for each page. Read-only: investigations are started and edited in the
/// browser workstation, and opening a page opens it there.
/// </summary>
public sealed class InvestigationsViewModel : BindableBase
{
    private readonly ApiClientService _apiClient;
    private readonly Action<string> _openUrl;
    private WorkstationTableModel<InvestigationPageRow>? _table;
    private InvestigationDto? _selected;
    private InvestigationFreshnessDto? _freshness;
    private string? _freshnessFailure;
    private string _statusText = "Loading your investigations.";
    private string _summaryText = string.Empty;
    private bool _isLoading;

    public InvestigationsViewModel(ApiClientService apiClient, Action<string>? openUrl = null)
    {
        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
        _openUrl = openUrl ?? (url => Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true }));
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsLoading);
        OpenPageCommand = new RelayCommand<InvestigationPageRow?>(OpenPage);
    }

    public IAsyncRelayCommand RefreshCommand { get; }

    public IRelayCommand<InvestigationPageRow?> OpenPageCommand { get; }

    public ObservableCollection<InvestigationDto> Investigations { get; } = [];

    public ObservableCollection<InvestigationPageRow> Rows { get; } = [];

    public WorkstationTableModel<InvestigationPageRow> Table => _table ??= new(
        Rows,
        [
            new("Page", nameof(InvestigationPageRow.Label), 180),
            new("Added", nameof(InvestigationPageRow.Added), 140),
            new("Since added", nameof(InvestigationPageRow.Status), 140),
            new("Detail", nameof(InvestigationPageRow.Detail), 340),
            new("Route", nameof(InvestigationPageRow.Route), 300)
        ],
        "Investigation pages",
        "No pages yet",
        "Add pages to this investigation from the browser workstation.");

    public InvestigationDto? SelectedInvestigation
    {
        get => _selected;
        set
        {
            if (SetProperty(ref _selected, value))
            {
                RaisePropertyChanged(nameof(Notes));
                _ = LoadFreshnessAsync();
            }
        }
    }

    public string Notes => _selected?.Notes ?? string.Empty;

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string SummaryText
    {
        get => _summaryText;
        private set => SetProperty(ref _summaryText, value);
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
                RefreshCommand.NotifyCanExecuteChanged();
        }
    }

    public Task InitializeAsync(CancellationToken ct = default) => RefreshAsync(ct);

    internal async Task RefreshAsync(CancellationToken ct = default)
    {
        IsLoading = true;
        StatusText = "Loading your investigations.";
        try
        {
            var response = await _apiClient.GetWithResponseAsync<InvestigationDto[]>(UiApiRoutes.WorkstationInvestigations, ct).ConfigureAwait(true);
            ApplyList(response.Success ? response.Data : null, response.StatusCode);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            ApplyList(null, 0);
        }
        finally
        {
            IsLoading = false;
        }
    }

    internal void ApplyList(IReadOnlyList<InvestigationDto>? items, int statusCode)
    {
        var previous = _selected?.InvestigationId;
        Investigations.Clear();
        if (items is null)
        {
            // A failed read is not "no investigations".
            StatusText = statusCode == 501
                ? "This host does not keep investigations. Investigations started in a browser stay in that browser."
                : statusCode is 401 or 403
                    ? "Sign in to read your investigations."
                    : "Your investigations could not be loaded. Retry after the workstation API is reachable.";
            SelectedInvestigation = null;
            ApplyRows();
            return;
        }

        foreach (var item in items)
            Investigations.Add(item);
        StatusText = items.Count == 0
            ? "No investigations yet. Start one in the browser workstation (Ctrl+K, Open investigations)."
            : $"{items.Count} {(items.Count == 1 ? "investigation" : "investigations")}. Personal working state, never a record; reopened pages show records as they are now.";
        SelectedInvestigation = Investigations.FirstOrDefault(item => item.InvestigationId == previous) ?? Investigations.FirstOrDefault();
    }

    internal async Task LoadFreshnessAsync(CancellationToken ct = default)
    {
        _freshness = null;
        _freshnessFailure = null;
        var selected = _selected;
        ApplyRows();
        if (selected is null || selected.Pages.Count == 0)
            return;

        try
        {
            var response = await _apiClient.GetWithResponseAsync<InvestigationFreshnessDto>(
                InvestigationPresentation.FreshnessRoute(selected.InvestigationId), ct).ConfigureAwait(true);
            if (!ReferenceEquals(selected, _selected))
                return;
            _freshness = response.Success ? response.Data : null;
            _freshnessFailure = response.Success ? null : "the host did not answer the change check";
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            _freshnessFailure = "the workstation API is not reachable";
        }

        ApplyRows();
    }

    private void ApplyRows()
    {
        Rows.Clear();
        if (_selected is null)
        {
            SummaryText = string.Empty;
            return;
        }

        foreach (var row in InvestigationPresentation.BuildRows(_selected, _freshness))
            Rows.Add(row);
        SummaryText = InvestigationPresentation.Summarize(_selected, _freshness, _freshnessFailure);
    }

    private void OpenPage(InvestigationPageRow? row)
    {
        if (row is null)
            return;
        var url = InvestigationPresentation.BrowserWorkstationUrl(_apiClient.BaseUrl, row.Route);
        if (url is null)
        {
            StatusText = "This page cannot be opened: the workstation address or the page route is not usable.";
            return;
        }

        _openUrl(url);
    }
}
