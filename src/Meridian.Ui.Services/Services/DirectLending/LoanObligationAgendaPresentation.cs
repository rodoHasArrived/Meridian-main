using System.Globalization;
using Meridian.Contracts.DirectLending;

namespace Meridian.Ui.Services.DirectLending;

/// <summary>Which agenda rows are shown. Mirrors the browser loan book's agenda filters.</summary>
public enum LoanObligationAgendaFilter
{
    /// <summary>Past due, due today or due soon with an amount outstanding.</summary>
    NeedsAttention,

    /// <summary>Any obligation with an amount outstanding.</summary>
    Outstanding,

    /// <summary>Every obligation in the window, including covered ones.</summary>
    All,
}

/// <summary>How the agenda read ended.</summary>
public enum LoanObligationAgendaReadState
{
    NotLoaded,
    Loaded,
    PermissionDenied,
    ServiceUnavailable,
    Failed,
}

/// <summary>One agenda row, formatted in the obligation's own currency.</summary>
public sealed record LoanObligationAgendaRow(
    Guid LoanId,
    Guid ProjectedCashFlowId,
    string Facility,
    DateOnly DueDate,
    string Component,
    string Currency,
    string Expected,
    string Covered,
    string Outstanding,
    string Attention,
    string Detail,
    string? Amendment,
    string Basis,
    string AccessibleText);

/// <summary>Desktop-ready agenda. Every figure is the server's; nothing here is recomputed.</summary>
public sealed record LoanObligationAgendaPresentationModel(
    LoanObligationAgendaReadState State,
    string StatusText,
    string MethodText,
    int NeedsAttentionCount,
    int OutstandingCount,
    int AllCount,
    IReadOnlyList<LoanObligationAgendaRow> Rows,
    IReadOnlyList<string> TotalLines,
    IReadOnlyList<string> LoanNotices,
    IReadOnlyList<string> Warnings,
    string EmptyText);

/// <summary>
/// Shared desktop presentation of the book-wide debt-service agenda served by
/// <c>GET /api/loans/obligations/agenda</c>, the same contract the browser loan book reads. It only
/// filters and labels the server's rows: amounts are never summed across currencies, an expected
/// amount is never shown as received, a passed due date never reads as covered, and a loan the
/// server could not read is listed as a notice rather than counted as zero.
/// </summary>
public static class LoanObligationAgendaPresentation
{
    /// <summary>Calendar days the desktop agenda looks ahead. Matches the per-loan obligation view.</summary>
    public const int HorizonDays = 90;

    /// <summary>Outstanding obligations due within this many days are flagged as due soon.</summary>
    public const int DueSoonDays = 7;

    public static IReadOnlyList<string> FilterLabels { get; } = ["Needs attention", "Outstanding", "All in window"];

    /// <summary>The agenda route with an explicit as-of date and windows, so the read is reproducible.</summary>
    public static string BuildRoute(DateOnly asOf) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{UiApiRoutes.DirectLendingObligationAgenda}?asOf={asOf:yyyy-MM-dd}&horizonDays={HorizonDays}&dueSoonDays={DueSoonDays}");

    public static LoanObligationAgendaFilter ParseFilter(string? label) => label switch
    {
        "Outstanding" => LoanObligationAgendaFilter.Outstanding,
        "All in window" => LoanObligationAgendaFilter.All,
        _ => LoanObligationAgendaFilter.NeedsAttention,
    };

    public static LoanObligationAgendaPresentationModel NotLoaded() =>
        Empty(LoanObligationAgendaReadState.NotLoaded, "Debt-service agenda not loaded yet.");

    public static LoanObligationAgendaPresentationModel Loading() =>
        Empty(LoanObligationAgendaReadState.NotLoaded, "Loading the debt-service agenda.");

    /// <summary>
    /// A failed read. It is never presented as an empty book or as nothing due.
    /// </summary>
    public static LoanObligationAgendaPresentationModel Failure(int statusCode, bool isConnectionError) =>
        isConnectionError
            ? Empty(LoanObligationAgendaReadState.Failed, "Debt-service agenda could not be loaded: the workstation API is unreachable. Nothing is known about what is due.")
            : statusCode switch
            {
                401 or 403 => Empty(LoanObligationAgendaReadState.PermissionDenied, "Debt-service agenda requires the View Direct Lending permission. Nothing was read."),
                501 or 503 => Empty(LoanObligationAgendaReadState.ServiceUnavailable, "Debt-service agenda unavailable: this host has not configured direct lending. Nothing is known about what is due."),
                _ => Empty(LoanObligationAgendaReadState.Failed, string.Create(CultureInfo.InvariantCulture,
                    $"Debt-service agenda could not be loaded (HTTP {statusCode}). Nothing is known about what is due; refresh to retry.")),
            };

    public static LoanObligationAgendaPresentationModel Build(LoanObligationAgendaDto agenda, LoanObligationAgendaFilter filter)
    {
        ArgumentNullException.ThrowIfNull(agenda);
        var items = agenda.Items ?? [];
        var loans = agenda.Loans ?? [];
        var rows = items.Where(item => Matches(item, filter)).Select(BuildRow).ToArray();
        var pastDue = items.Count(static item => item.Attention == "PastDue");
        var dueSoon = items.Count(static item => item.Attention is "DueToday" or "DueSoon");

        var status = agenda.Status switch
        {
            "Unavailable" => $"Obligations unavailable. {agenda.StatusDetail}",
            _ when pastDue > 0 => string.Create(CultureInfo.InvariantCulture,
                $"{pastDue} past-due obligation(s) and {dueSoon} due within {agenda.DueSoonDays} day(s). {agenda.StatusDetail}"),
            _ when dueSoon > 0 => string.Create(CultureInfo.InvariantCulture,
                $"Nothing past due; {dueSoon} due within {agenda.DueSoonDays} day(s). {agenda.StatusDetail}"),
            _ => $"Nothing past due or due soon. {agenda.StatusDetail}",
        };
        if (agenda.Status == "Partial")
            status += " Some loans are missing or carry warnings; see the notices.";

        var method = string.Create(CultureInfo.InvariantCulture,
            $"As of {agenda.AsOf:yyyy-MM-dd}, next {agenda.HorizonDays} day(s). Receipts attributed oldest-due-first within component and currency ({agenda.AttributionMethod}). Coverage is for review: it is not a posting, a reconciliation result or an approval.");

        var totals = (agenda.Totals ?? []).Select(static total =>
        {
            var excess = total.ExcessAmount > 0m
                ? $"; received beyond expected {Money(total.ExcessAmount, total.Currency)}"
                : string.Empty;
            return string.Create(CultureInfo.InvariantCulture,
                $"{total.Component} {total.Currency} across {total.LoanCount} loan(s): expected {Money(total.ExpectedAmount, total.Currency)}, covered {Money(total.AttributedAmount, total.Currency)}, outstanding {Money(total.OutstandingAmount, total.Currency)}, past due {Money(total.PastDueOutstandingAmount, total.Currency)}{excess}.");
        }).ToArray();

        var notices = new List<string>();
        foreach (var loan in loans)
        {
            var name = Facility(loan.FacilityName, loan.LoanId);
            if (loan.ViewStatus is "Unavailable" or "ReadFailed")
            {
                notices.Add($"{name}: {loan.StatusDetail}");
                continue;
            }
            if (loan.PossibleDuplicateReceiptCount > 0)
                notices.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{name}: {loan.PossibleDuplicateReceiptCount} receipt(s) look like repeated intake and cover nothing until reviewed."));
            if (loan.UnattributedReceiptCount > loan.PossibleDuplicateReceiptCount)
                notices.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{name}: {loan.UnattributedReceiptCount - loan.PossibleDuplicateReceiptCount} other receipt(s) not counted against an obligation."));
            if (loan.RetiredObligationCount > 0)
                notices.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{name}: {loan.RetiredObligationCount} obligation(s) from prior terms are no longer expected."));
            if (loan.Reconciliation is { OpenExceptionCount: > 0 } reconciliation)
                notices.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{name}: {reconciliation.OpenExceptionCount} open reconciliation exception(s) on run {reconciliation.ReconciliationRunId:D}."));
        }

        var empty = agenda.Status == "Unavailable"
            ? "No loan's obligations could be established. Request a projection on a loan first."
            : loans.Count == 0
                ? "No loan is in the book."
                : filter switch
                {
                    LoanObligationAgendaFilter.NeedsAttention => "Nothing past due or due soon with an amount outstanding. Choose another filter to see the rest of the window.",
                    LoanObligationAgendaFilter.Outstanding => "No amount outstanding in the window.",
                    _ => "No obligation falls in the window.",
                };

        return new(LoanObligationAgendaReadState.Loaded, status, method,
            items.Count(item => Matches(item, LoanObligationAgendaFilter.NeedsAttention)),
            items.Count(item => Matches(item, LoanObligationAgendaFilter.Outstanding)),
            items.Count,
            rows, totals, notices, agenda.Warnings ?? [], empty);
    }

    internal static bool Matches(LoanObligationAgendaItemDto item, LoanObligationAgendaFilter filter) => filter switch
    {
        LoanObligationAgendaFilter.NeedsAttention => item.Attention is "PastDue" or "DueToday" or "DueSoon",
        LoanObligationAgendaFilter.Outstanding => item.OutstandingAmount > 0m,
        _ => true,
    };

    internal static string AttentionLabel(string attention) => attention switch
    {
        "PastDue" => "Past due",
        "DueToday" => "Due today",
        "DueSoon" => "Due soon",
        "Covered" => "Covered",
        "Scheduled" => "Scheduled",
        _ => attention,
    };

    internal static string DetailLabel(LoanObligationAgendaItemDto item)
    {
        if (item.Attention == "PastDue")
            return item.DaysPastDue > 0 ? Plural(item.DaysPastDue, "day") + " past due" : "Past due date";
        return item.FulfillmentStatus switch
        {
            "Fulfilled" => item.DaysLate is > 0 ? "Covered " + Plural(item.DaysLate.Value, "day") + " late" : "Covered on time",
            "Partial" => "Partly covered",
            "NothingDue" => "Nothing due",
            _ => item.ReceiptCount == 0 ? "No receipt yet" : "Not covered",
        };
    }

    private static LoanObligationAgendaRow BuildRow(LoanObligationAgendaItemDto item)
    {
        var facility = Facility(item.FacilityName, item.LoanId);
        var attention = AttentionLabel(item.Attention);
        var detail = DetailLabel(item);
        var amendment = item.PriorExpectedAmount is { } prior ? $"Was {Money(prior, item.Currency)} under prior terms" : null;
        var expected = Money(item.ExpectedAmount, item.Currency);
        var covered = Money(item.AttributedAmount, item.Currency);
        var outstanding = Money(item.OutstandingAmount, item.Currency);
        var basis = string.Create(CultureInfo.InvariantCulture,
            $"Terms v{item.LoanTermsVersion}, projection run {item.ProjectionRunId:D}, flow {item.FlowSequenceNumber} ({item.FlowType})");
        var accessible = string.Create(CultureInfo.InvariantCulture,
            $"{facility}, {item.Component} due {item.DueDate:yyyy-MM-dd}: {attention}, {detail}. Expected {expected}, covered {covered}, outstanding {outstanding}.{(amendment is null ? string.Empty : " " + amendment + ".")}");
        return new(item.LoanId, item.ProjectedCashFlowId, facility, item.DueDate, item.Component, item.Currency,
            expected, covered, outstanding, attention, detail, amendment, basis, accessible);
    }

    private static LoanObligationAgendaPresentationModel Empty(LoanObligationAgendaReadState state, string status) =>
        new(state, status, string.Empty, 0, 0, 0, [], [], [], [], status);

    private static string Facility(string? name, Guid loanId) =>
        string.IsNullOrWhiteSpace(name) ? loanId.ToString("D") : name.Trim();

    // Always the obligation's own ISO currency, never the workstation's culture currency.
    private static string Money(decimal amount, string currency) =>
        string.IsNullOrWhiteSpace(currency)
            ? "Not available"
            : string.Create(CultureInfo.InvariantCulture, $"{amount:N2} {currency.Trim().ToUpperInvariant()}");

    private static string Plural(int count, string word) =>
        string.Create(CultureInfo.InvariantCulture, $"{count} {word}{(count == 1 ? string.Empty : "s")}");
}
