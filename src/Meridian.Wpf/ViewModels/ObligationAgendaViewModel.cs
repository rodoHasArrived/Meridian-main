using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Operations;
using Meridian.Ui.Services;
using Meridian.Wpf.Workstation.Models;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// One agenda row as the desktop shows it. Amounts are pre-formatted so a missing amount reads
/// "Not established" rather than a blank or a zero.
/// </summary>
public sealed record ObligationAgendaRow(
    string ItemId,
    DateOnly DueDate,
    string Source,
    string Subject,
    string Event,
    string Expected,
    string Settled,
    string Outstanding,
    string Attention,
    string Detail);

/// <summary>
/// Portfolio → Obligations on the desktop. Reads the shared
/// <c>/api/workstation/obligation-agenda</c> contract the browser also consumes, so both clients
/// show the same rows, sources and totals. The desktop only presents the server's figures; reading
/// requests no projection, receipt run, reconciliation or posting.
/// </summary>
public sealed class ObligationAgendaViewModel : BindableBase
{
    internal const int DefaultHorizonDays = 90;

    private static readonly HashSet<string> NeedsAttention = new(StringComparer.Ordinal) { "PastDue", "NeedsReview", "DueToday", "DueSoon" };
    private static readonly HashSet<string> Closed = new(StringComparer.Ordinal) { "Covered", "Elapsed" };

    private readonly ApiClientService _apiClient;
    private FinancialObligationAgendaDto? _agenda;
    private WorkstationTableModel<ObligationAgendaRow>? _table;
    private string _statusText = "Loading the obligation agenda.";
    private string _sourcesText = string.Empty;
    private string _totalsText = string.Empty;
    private string _ledgerBookIdText = string.Empty;
    private string _selectedFilter = "Needs attention";
    private int _horizonDays = DefaultHorizonDays;
    private bool _isLoading;

    public ObligationAgendaViewModel(ApiClientService apiClient)
    {
        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsLoading);
    }

    public IAsyncRelayCommand RefreshCommand { get; }

    public ObservableCollection<ObligationAgendaRow> Rows { get; } = [];

    public IReadOnlyList<string> Filters { get; } = ["Needs attention", "Open", "All in window"];

    public IReadOnlyList<int> Horizons { get; } = [30, 90, 180, 365];

    public WorkstationTableModel<ObligationAgendaRow> Table => _table ??= new(
        Rows,
        [
            new("Date", nameof(ObligationAgendaRow.DueDate), 95, "{0:yyyy-MM-dd}"),
            new("Source", nameof(ObligationAgendaRow.Source), 150),
            new("Subject", nameof(ObligationAgendaRow.Subject), 170),
            new("Event", nameof(ObligationAgendaRow.Event), 130),
            new("Expected", nameof(ObligationAgendaRow.Expected), 120),
            new("Received or covered", nameof(ObligationAgendaRow.Settled), 130),
            new("Outstanding", nameof(ObligationAgendaRow.Outstanding), 120),
            new("Status", nameof(ObligationAgendaRow.Attention), 120),
            new("Detail", nameof(ObligationAgendaRow.Detail), 280)
        ],
        "Obligation agenda",
        "Nothing matches this filter",
        "No item from the sources read falls in this filter and window. Sources that could not be read are listed above, not counted as zero.");

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    /// <summary>Each source's availability, one per line.</summary>
    public string SourcesText
    {
        get => _sourcesText;
        private set => SetProperty(ref _sourcesText, value);
    }

    /// <summary>Totals per category and currency, plus warnings.</summary>
    public string TotalsText
    {
        get => _totalsText;
        private set => SetProperty(ref _totalsText, value);
    }

    /// <summary>Optional ledger book id; bond income, capital calls and intercompany deadlines need one.</summary>
    public string LedgerBookIdText
    {
        get => _ledgerBookIdText;
        set => SetProperty(ref _ledgerBookIdText, value?.Trim() ?? string.Empty);
    }

    public string SelectedFilter
    {
        get => _selectedFilter;
        set
        {
            if (SetProperty(ref _selectedFilter, value))
                ApplyFilter();
        }
    }

    public int HorizonDays
    {
        get => _horizonDays;
        set => SetProperty(ref _horizonDays, value);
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
        if (!string.IsNullOrEmpty(LedgerBookIdText) && !Guid.TryParse(LedgerBookIdText, out _))
        {
            StatusText = "Enter a ledger book id as a GUID, or leave it empty for loans and dividends only.";
            return;
        }

        IsLoading = true;
        StatusText = "Loading the obligation agenda.";
        try
        {
            var response = await _apiClient.GetWithResponseAsync<FinancialObligationAgendaDto>(
                BuildEndpoint(DateOnly.FromDateTime(DateTime.UtcNow), HorizonDays, LedgerBookIdText), ct).ConfigureAwait(true);
            Apply(response.Success ? response.Data : null, response.StatusCode);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            Apply(null, 0);
        }
        finally
        {
            IsLoading = false;
        }
    }

    internal static string BuildEndpoint(DateOnly asOf, int horizonDays, string? ledgerBookId)
    {
        var endpoint = string.Create(CultureInfo.InvariantCulture,
            $"/api/workstation/obligation-agenda?asOf={asOf:yyyy-MM-dd}&horizonDays={horizonDays}");
        return string.IsNullOrWhiteSpace(ledgerBookId) ? endpoint : $"{endpoint}&ledgerBookId={Uri.EscapeDataString(ledgerBookId.Trim())}";
    }

    internal void Apply(FinancialObligationAgendaDto? agenda, int statusCode)
    {
        _agenda = agenda;
        if (agenda is null)
        {
            // A failed or refused read is not "nothing due".
            Rows.Clear();
            StatusText = statusCode == 403
                ? "You do not have a permission that can read any obligation source."
                : "The obligation agenda could not be loaded. Retry after the workstation API is reachable.";
            SourcesText = string.Empty;
            TotalsText = string.Empty;
            return;
        }

        StatusText = BuildStatus(agenda);
        SourcesText = BuildSources(agenda);
        TotalsText = BuildTotals(agenda);
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        Rows.Clear();
        if (_agenda is null)
            return;
        foreach (var row in Filter(_agenda, SelectedFilter))
            Rows.Add(row);
    }

    internal static IReadOnlyList<ObligationAgendaRow> Filter(FinancialObligationAgendaDto agenda, string filter)
    {
        var labels = agenda.Sources.ToDictionary(static source => source.Source, static source => source.Label, StringComparer.Ordinal);
        return agenda.Items
            .Where(item => filter switch
            {
                "Needs attention" => NeedsAttention.Contains(item.Attention),
                "Open" => !Closed.Contains(item.Attention),
                _ => true
            })
            .Select(item => new ObligationAgendaRow(item.ItemId, item.DueDate, labels.GetValueOrDefault(item.Source, item.Source),
                item.Subject, item.EventKind, Money(item.ExpectedAmount, item.Currency), Money(item.SettledAmount, item.Currency),
                Money(item.OutstandingAmount, item.Currency), AttentionLabel(item.Attention), item.Detail))
            .ToArray();
    }

    internal static string Money(decimal? amount, string? currency)
        => amount is { } value && !string.IsNullOrWhiteSpace(currency)
            ? string.Create(CultureInfo.InvariantCulture, $"{currency.Trim().ToUpperInvariant()} {value:N2}")
            : "Not established";

    internal static string AttentionLabel(string attention) => attention switch
    {
        "PastDue" => "Past due",
        "NeedsReview" => "Needs review",
        "DueToday" => "Due today",
        "DueSoon" => "Due soon",
        "Covered" => "Covered",
        "Scheduled" => "Scheduled",
        "Elapsed" => "Date passed, outcome not tracked",
        _ => attention
    };

    internal static string BuildStatus(FinancialObligationAgendaDto agenda)
    {
        if (string.Equals(agenda.Status, "Unavailable", StringComparison.Ordinal))
            return $"No source could be read. {agenda.StatusDetail}";
        var pastDue = agenda.Items.Count(static item => item.Attention == "PastDue");
        var review = agenda.Items.Count(static item => item.Attention == "NeedsReview");
        var headline = pastDue + review == 0
            ? "Nothing past due in the sources read."
            : string.Create(CultureInfo.InvariantCulture, $"{pastDue} past due and {review} needing review.");
        return $"{headline} {agenda.StatusDetail}";
    }

    internal static string BuildSources(FinancialObligationAgendaDto agenda)
        => string.Join(Environment.NewLine, agenda.Sources.Select(static source =>
            string.Create(CultureInfo.InvariantCulture,
                $"{source.Label}: {SourceStatusLabel(source.Status)}{(source.Status is "Included" or "Partial" ? $" ({source.ItemCount} item(s))" : string.Empty)}. {source.Detail}")));

    internal static string SourceStatusLabel(string status) => status switch
    {
        "Included" => "included",
        "Partial" => "included with warnings",
        "Unavailable" => "nothing established",
        "RequiresLedgerBook" => "enter a ledger book",
        "NotAuthorized" => "not authorized",
        "NotConfigured" => "not configured",
        "NoRetainedObservation" => "no retained run",
        "NoAuthority" => "no source record in Meridian",
        "ReadFailed" => "could not be read",
        _ => status
    };

    internal static string BuildTotals(FinancialObligationAgendaDto agenda)
    {
        var lines = agenda.Totals.Select(static total => string.Create(CultureInfo.InvariantCulture,
            $"{total.Category} {total.Currency}: expected {total.ExpectedAmount:N2}, received {total.SettledAmount:N2}, outstanding {total.OutstandingAmount:N2}, past due {total.PastDueOutstandingAmount:N2}.")).ToList();
        lines.Add(string.Create(CultureInfo.InvariantCulture,
            $"As of {agenda.AsOf:yyyy-MM-dd}, {agenda.HorizonDays} days ahead. Currencies are never combined; rows without an established amount are not in these totals. Read-only: nothing here records a payment, runs a reconciliation or posts."));
        lines.AddRange(agenda.Warnings);
        return string.Join(Environment.NewLine, lines);
    }
}
