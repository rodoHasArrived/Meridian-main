using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Api;
using Meridian.Contracts.DirectLending;
using Meridian.Ui.Services;
using Meridian.Ui.Services.DirectLending;
using Meridian.Wpf.Workstation.Models;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// Book-wide debt-service agenda, read from the shared <c>/api/loans/obligations/agenda</c>
/// contract that the browser loan book also consumes and presented through the shared
/// <see cref="LoanObligationAgendaPresentation"/>. Every figure is the server's per-loan obligation
/// view; the desktop filters and labels only. Reading it requests no projection, reconciliation,
/// case or posting, and opening a row only selects that loan.
/// </summary>
public sealed partial class DirectLendingViewModel
{
    /// <summary>Position of the Obligations tab in the page's tables tab control.</summary>
    internal const int ObligationsTabIndex = 2;

    private WorkstationTableModel<LoanObligationAgendaRow>? _agendaTable;
    private LoanObligationAgendaDto? _agenda;
    private LoanObligationAgendaPresentationModel _agendaModel = LoanObligationAgendaPresentation.NotLoaded();
    private string _selectedAgendaFilter = LoanObligationAgendaPresentation.FilterLabels[0];
    private LoanObligationAgendaRow? _selectedAgendaRow;
    private int _selectedTablesTabIndex;
    private string _agendaOpenText = string.Empty;
    private int _agendaReadVersion;

    public ObservableCollection<LoanObligationAgendaRow> AgendaRows { get; } = [];

    public IReadOnlyList<string> AgendaFilters => LoanObligationAgendaPresentation.FilterLabels;

    public WorkstationTableModel<LoanObligationAgendaRow> AgendaTable => _agendaTable ??= new(
        AgendaRows,
        [
            new("Due", nameof(LoanObligationAgendaRow.DueDate), 95, "{0:yyyy-MM-dd}"),
            new("Attention", nameof(LoanObligationAgendaRow.Attention), 90),
            new("Facility", nameof(LoanObligationAgendaRow.Facility), 170),
            new("Component", nameof(LoanObligationAgendaRow.Component), 95),
            new("Expected", nameof(LoanObligationAgendaRow.Expected), 130),
            new("Covered", nameof(LoanObligationAgendaRow.Covered), 130),
            new("Outstanding", nameof(LoanObligationAgendaRow.Outstanding), 130),
            new("Detail", nameof(LoanObligationAgendaRow.Detail), 140),
            new("Prior terms", nameof(LoanObligationAgendaRow.Amendment), 200)
        ],
        "Debt-service agenda",
        "No obligations for this filter",
        "Nothing matches the selected filter in the next 90 days, or the agenda could not be read (see the status above).");

    public IAsyncRelayCommand RefreshAgendaCommand => _refreshAgendaCommand ??= new AsyncRelayCommand(() => LoadAgendaAsync());

    private IAsyncRelayCommand? _refreshAgendaCommand;

    public LoanObligationAgendaReadState AgendaState => _agendaModel.State;

    public string AgendaStatusText => _agendaModel.StatusText;

    public string AgendaMethodText => _agendaModel.MethodText;

    public string AgendaCountsText => _agendaModel.State == LoanObligationAgendaReadState.Loaded
        ? $"Needs attention {_agendaModel.NeedsAttentionCount} · Outstanding {_agendaModel.OutstandingCount} · All in window {_agendaModel.AllCount}"
        : string.Empty;

    /// <summary>Per component and currency. Currencies are never combined.</summary>
    public string AgendaTotalsText => string.Join(Environment.NewLine, _agendaModel.TotalLines);

    /// <summary>Loans that could not be read, repeated intake, retired obligations, open exceptions and server warnings.</summary>
    public string AgendaNoticesText => string.Join(Environment.NewLine, _agendaModel.LoanNotices.Concat(_agendaModel.Warnings));

    public string AgendaEmptyText => _agendaModel.EmptyText;

    /// <summary>What opening the last agenda row did.</summary>
    public string AgendaOpenText
    {
        get => _agendaOpenText;
        private set => SetProperty(ref _agendaOpenText, value);
    }

    public string SelectedAgendaFilter
    {
        get => _selectedAgendaFilter;
        set
        {
            if (SetProperty(ref _selectedAgendaFilter, value))
                ApplyAgenda();
        }
    }

    public int SelectedTablesTabIndex
    {
        get => _selectedTablesTabIndex;
        set => SetProperty(ref _selectedTablesTabIndex, value);
    }

    /// <summary>Selecting a row opens that loan's own Due obligations view. It changes no record.</summary>
    public LoanObligationAgendaRow? SelectedAgendaRow
    {
        get => _selectedAgendaRow;
        set
        {
            if (SetProperty(ref _selectedAgendaRow, value) && value is not null)
                OpenAgendaLoan(value);
        }
    }

    internal async Task LoadAgendaAsync(CancellationToken ct = default)
    {
        var version = ++_agendaReadVersion;
        _agendaModel = LoanObligationAgendaPresentation.Loading();
        _agenda = null;
        AgendaRows.Clear();
        RaiseAgendaChanged();
        try
        {
            var route = LoanObligationAgendaPresentation.BuildRoute(DateOnly.FromDateTime(DateTime.UtcNow));
            var response = await _apiClient.GetWithResponseAsync<LoanObligationAgendaDto>(route, ct).ConfigureAwait(true);
            if (version != _agendaReadVersion)
                return;
            ApplyAgendaResponse(response);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            if (version == _agendaReadVersion)
                ApplyAgendaResponse(ApiResponse<LoanObligationAgendaDto>.Fail("The agenda read failed.", isConnectionError: true));
        }
    }

    internal void ApplyAgendaResponse(ApiResponse<LoanObligationAgendaDto> response)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.Success && response.Data is { } agenda)
        {
            _agenda = agenda;
            ApplyAgenda();
            return;
        }

        // A failed or refused read is never shown as "nothing due".
        _agenda = null;
        _agendaModel = LoanObligationAgendaPresentation.Failure(response.StatusCode, response.IsConnectionError || response.StatusCode == 0);
        AgendaRows.Clear();
        RaiseAgendaChanged();
    }

    private void ApplyAgenda()
    {
        if (_agenda is null)
            return;
        _agendaModel = LoanObligationAgendaPresentation.Build(_agenda, LoanObligationAgendaPresentation.ParseFilter(SelectedAgendaFilter));
        AgendaRows.Clear();
        foreach (var row in _agendaModel.Rows)
            AgendaRows.Add(row);
        RaiseAgendaChanged();
    }

    internal void OpenAgendaLoan(LoanObligationAgendaRow row)
    {
        var loan = _allLoans.FirstOrDefault(candidate => candidate.LoanId == row.LoanId);
        if (loan is null)
        {
            AgendaOpenText = $"{row.Facility} is not in the loaded loan list. Refresh the portfolio, then open it again.";
            return;
        }

        if (!Loans.Contains(loan))
        {
            // The loan is hidden by the list filters; clear them so it can be selected.
            SearchText = string.Empty;
            SelectedStatusFilter = "All";
        }

        SelectedLoan = Loans.FirstOrDefault(candidate => candidate.LoanId == row.LoanId) ?? SelectedLoan;
        SelectedTablesTabIndex = ObligationsTabIndex;
        AgendaOpenText = $"Opened {row.Facility}: its Due obligations tab shows the same figures with each receipt.";
    }

    private void RaiseAgendaChanged()
    {
        OnPropertyChanged(nameof(AgendaState));
        OnPropertyChanged(nameof(AgendaStatusText));
        OnPropertyChanged(nameof(AgendaMethodText));
        OnPropertyChanged(nameof(AgendaCountsText));
        OnPropertyChanged(nameof(AgendaTotalsText));
        OnPropertyChanged(nameof(AgendaNoticesText));
        OnPropertyChanged(nameof(AgendaEmptyText));
    }
}
