using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Ledger;

namespace Meridian.Ui.Services.Services.Accounting;

/// <summary>One ledger book row of the desktop agreement overview, with display text per section.</summary>
public sealed record IntercompanyAgreementOverviewBookRow(
    Guid LedgerBookId, string Book, string PartyRole,
    string Profiles, string AccrualSchedules, string Proposals, string Breaks, string Confirmations, string Cases, string JournalLines,
    string Reasons, IntercompanyAgreementOverviewBookDto Source);

/// <summary>
/// Desktop presentation of the read-only agreement overview. It consumes the same shared endpoint as
/// the browser and offers no commands beyond loading. Only the latest selection's result is kept.
/// </summary>
public sealed partial class IntercompanyAgreementOverviewWorkspace : ObservableObject, IDisposable
{
    private readonly IWorkstationIntercompanyAgreementApiClient _client;
    private CancellationTokenSource? _load;
    private int _generation;
    private Guid? _agreementId;
    private DateOnly _asOf;
    private bool _expanded, _loading, _disposed;
    private string _status = "Open an agreement to see its overview.";
    private string _header = "";
    private string _diagnostics = "";
    private IntercompanyAgreementOverviewDto? _overview;
    private IntercompanyAgreementOverviewBookRow? _selectedBook;

    public IntercompanyAgreementOverviewWorkspace(IWorkstationIntercompanyAgreementApiClient client)
    {
        _client = client;
        RefreshCommand = new AsyncRelayCommand(LoadAsync, () => !IsLoading && _agreementId is not null);
    }

    public ObservableCollection<IntercompanyAgreementOverviewBookRow> Books { get; } = [];
    public ObservableCollection<IntercompanyOverviewUpcomingDateDto> UpcomingDates { get; } = [];
    public IAsyncRelayCommand RefreshCommand { get; }
    public IntercompanyAgreementOverviewDto? Overview { get => _overview; private set => SetProperty(ref _overview, value); }
    public bool IsLoading { get => _loading; private set { if (SetProperty(ref _loading, value)) RefreshCommand.NotifyCanExecuteChanged(); } }
    public string StatusText { get => _status; private set => SetProperty(ref _status, value); }
    public string HeaderSummary { get => _header; private set => SetProperty(ref _header, value); }
    public string Diagnostics { get => _diagnostics; private set => SetProperty(ref _diagnostics, value); }
    public string ReadOnlyNotice => "Overview is read-only and advisory. It does not post journals, settle cash or change consolidation matching.";

    public IntercompanyAgreementOverviewBookRow? SelectedBook
    {
        get => _selectedBook;
        set { if (SetProperty(ref _selectedBook, value)) OnPropertyChanged(nameof(SelectedBookDetail)); }
    }

    public string SelectedBookDetail => SelectedBook is null ? "Select a book to see its top rows." : BookDetail(SelectedBook.Source);

    /// <summary>The overview loads only while expanded, so closed panels make no requests.</summary>
    public bool IsExpanded
    {
        get => _expanded;
        set
        {
            if (SetProperty(ref _expanded, value) && value && _agreementId is not null && Overview is null && !IsLoading)
                _ = LoadAsync();
        }
    }

    /// <summary>Selects the agreement to show. Clears the previous result and cancels any load in flight.</summary>
    public void Select(Guid? agreementId, DateOnly asOf)
    {
        if (_disposed || agreementId == _agreementId && asOf == _asOf && (Overview is not null || IsLoading))
            return;
        CancelLoad();
        _agreementId = agreementId;
        _asOf = asOf;
        Clear(agreementId is null ? "Open an agreement to see its overview." : "Expand the overview to load it.");
        RefreshCommand.NotifyCanExecuteChanged();
        if (agreementId is not null && IsExpanded)
            _ = LoadAsync();
    }

    public async Task LoadAsync()
    {
        if (_disposed || _agreementId is not { } agreementId)
            return;
        CancelLoad();
        var generation = ++_generation;
        var cancellation = _load = new CancellationTokenSource();
        Clear("Loading the agreement overview…");
        IsLoading = true;
        try
        {
            var response = await _client.GetAgreementOverviewAsync(agreementId, _asOf, null, cancellation.Token);
            if (generation != _generation)
                return;
            if (!response.Success || response.Data is null)
            {
                StatusText = response.ErrorMessage ?? "The agreement overview is unavailable.";
                return;
            }
            Apply(response.Data);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { /* Superseded by a newer selection. */ }
        finally
        {
            if (generation == _generation)
                IsLoading = false;
        }
    }

    private void Apply(IntercompanyAgreementOverviewDto overview)
    {
        Overview = overview;
        var header = overview.Header;
        HeaderSummary = string.Join(" · ", new[]
        {
            $"{header.EffectiveStatus} as of {header.AsOf:yyyy-MM-dd}",
            header.DaysToExpiry is { } days ? $"ends in {days} days" : null,
            header.PendingProposalState is { } state ? $"{header.PendingProposalAction?.ToString() ?? "Pending"} proposal {state}" : null
        }.Where(part => part is not null));
        foreach (var date in overview.UpcomingDates)
            UpcomingDates.Add(date);
        foreach (var book in overview.Books)
            Books.Add(Row(book));
        Diagnostics = string.Join(Environment.NewLine, overview.Diagnostics);
        StatusText = overview.Books.Count == 0
            ? "No ledger books of either party are available to you."
            : overview.BooksTruncated ? "More books exist than the overview shows." : "Overview loaded.";
    }

    /// <summary>Count when readable; otherwise the access state, exactly as the browser labels it.</summary>
    public static string Cell(IntercompanyOverviewSectionStatusDto status) => status.State switch
    {
        IntercompanyOverviewSectionStateDto.Available => status.TotalCount.ToString(CultureInfo.InvariantCulture) + (status.IsTruncated ? "+" : ""),
        IntercompanyOverviewSectionStateDto.Empty => "None",
        IntercompanyOverviewSectionStateDto.NotPermitted => "No access",
        IntercompanyOverviewSectionStateDto.Unavailable => "Unavailable",
        _ => "Not applicable"
    };

    public static IntercompanyAgreementOverviewBookRow Row(IntercompanyAgreementOverviewBookDto book)
    {
        var sections = new (string Label, IntercompanyOverviewSectionStatusDto Status)[]
        {
            ("Profiles", book.Profiles.Status), ("Accrual schedules", book.AccrualSchedules.Status),
            ("Counterpart proposals", book.Proposals.Status), ("Aged breaks", book.Breaks.Status),
            ("Confirmations", book.Confirmations.Status), ("Cases", book.WorkItems.Status),
            ("Cited journal lines", book.JournalCoverage.Status)
        };
        var reasons = string.Join(Environment.NewLine, sections.Where(s => s.Status.Reason is not null).Select(s => $"{s.Label}: {s.Status.Reason}"));
        return new(book.LedgerBookId, book.BookName ?? book.LedgerBookId.ToString("D"), book.PartyRole,
            Cell(book.Profiles.Status), Cell(book.AccrualSchedules.Status), Cell(book.Proposals.Status), Cell(book.Breaks.Status),
            Cell(book.Confirmations.Status), Cell(book.WorkItems.Status), Cell(book.JournalCoverage.Status), reasons, book);
    }

    /// <summary>
    /// The Fund Ledger tab that holds each section's full, actionable list on the desktop. Accounting profiles have
    /// no desktop list; they continue in the browser workstation's Entity operations tab of the same name.
    /// </summary>
    public static string SourceDestination(string section) => section switch
    {
        "Profiles" => "the browser workstation's Accounting → Consolidation → Entity operations → Accounting profiles tab",
        "Accrual schedules" => "the Fund Ledger Accrual schedules tab",
        "Counterpart proposals" or "Aged breaks" => "the Fund Ledger Counterpart proposals tab",
        "Confirmations" => "the Fund Ledger Balance confirmation tab",
        "Cases" => "the Fund Ledger Lifecycle queue tab",
        _ => "its source screen"
    };

    private static string BookDetail(IntercompanyAgreementOverviewBookDto book)
    {
        static string Section(string label, IntercompanyOverviewSectionStatusDto status, IEnumerable<string> lines)
        {
            var rows = lines.ToArray();
            var body = status.State == IntercompanyOverviewSectionStateDto.Available
                ? string.Join(Environment.NewLine, rows.Select(line => "  • " + line))
                : "  " + Cell(status) + (status.Reason is null ? "" : " — " + status.Reason);
            // Name a screen the operator can open, never the API route: a refused or unavailable section gets no pointer
            // because its source screen would answer the same way.
            var readable = status.State is IntercompanyOverviewSectionStateDto.Available or IntercompanyOverviewSectionStateDto.Empty;
            var more = status.IsTruncated
                ? $"{Environment.NewLine}  Showing the first {rows.Length} of {status.TotalCount}. The full list is on {SourceDestination(label)}."
                : readable ? $"{Environment.NewLine}  Continue on {SourceDestination(label)}." : "";
            return label + Environment.NewLine + body + more;
        }
        return string.Join(Environment.NewLine + Environment.NewLine, new[]
        {
            Section("Profiles", book.Profiles.Status, book.Profiles.Items.Select(p => $"{p.ArrangementReference} · revision {p.RevisionNumber} · {p.Arrangement.Status}")),
            Section("Accrual schedules", book.AccrualSchedules.Status, book.AccrualSchedules.Items.Select(s => $"{s.Kind} · {s.Status}" + (s.ActiveFrom is { } from ? $" from {from:yyyy-MM-dd}" : ""))),
            Section("Counterpart proposals", book.Proposals.Status, book.Proposals.Items.Select(p => $"{p.Source.TransactionId} · {p.Source.EffectiveDate:yyyy-MM-dd} · {p.Status}")),
            Section("Aged breaks", book.Breaks.Status, book.Breaks.Items.Select(b => $"{b.TransactionId} · {b.Classification} · {b.AgeDays} days ({b.AgingBasis})")),
            Section("Confirmations", book.Confirmations.Status, book.Confirmations.Items.Select(c => $"{c.AsOf:yyyy-MM-dd} · {c.Status} · net {c.NetTransactionBalance.ToString(CultureInfo.InvariantCulture)}")
                .Concat(book.Confirmations.Findings.Select(f => $"Finding {f.Code}: {f.Message}"))),
            Section("Cases", book.WorkItems.Status, book.WorkItems.Items.Select(w => $"{w.FindingCode} · {w.State}" + (w.DaysOverdue is { } d ? $" · {d} days overdue" : "") + (w.Owner is { } o ? $" · {o}" : "")))
        });
    }

    private void Clear(string status)
    {
        Overview = null;
        Books.Clear();
        UpcomingDates.Clear();
        SelectedBook = null;
        HeaderSummary = "";
        Diagnostics = "";
        StatusText = status;
    }

    private void CancelLoad()
    {
        _generation++;
        _load?.Cancel();
        _load?.Dispose();
        _load = null;
        IsLoading = false;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        CancelLoad();
    }
}
