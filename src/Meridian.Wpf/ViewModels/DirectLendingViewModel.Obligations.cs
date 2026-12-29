using System.Collections.ObjectModel;
using System.Globalization;
using Meridian.Contracts.DirectLending;
using Meridian.Ui.Services;
using Meridian.Wpf.Workstation.Models;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// Due obligations for the selected loan, read from the shared <c>/api/loans/{id}/obligations</c>
/// contract that the browser loan book also consumes. The desktop only presents the server's
/// figures: expected amounts from the retained projection run, covered amounts from retained
/// receipts. Reading it requests no projection, reconciliation or posting.
/// </summary>
public sealed partial class DirectLendingViewModel
{
    internal const int ObligationHorizonDays = 90;

    private WorkstationTableModel<LoanObligationDto>? _obligationsTable;
    private string _obligationsStatusText = "Select a loan to read its due obligations.";
    private string _obligationsDetailText = string.Empty;

    public ObservableCollection<LoanObligationDto> Obligations { get; } = [];

    public ObservableCollection<LoanObligationUnattributedReceiptDto> UnattributedReceipts { get; } = [];

    public WorkstationTableModel<LoanObligationDto> ObligationsTable => _obligationsTable ??= new(
        Obligations,
        [
            new("Due", nameof(LoanObligationDto.DueDate), 95, "{0:yyyy-MM-dd}"),
            new("Component", nameof(LoanObligationDto.Component), 100),
            new("Currency", nameof(LoanObligationDto.Currency), 75),
            new("Expected", nameof(LoanObligationDto.ExpectedAmount), 110, "{0:N2}"),
            new("Covered", nameof(LoanObligationDto.AttributedAmount), 110, "{0:N2}"),
            new("Outstanding", nameof(LoanObligationDto.OutstandingAmount), 110, "{0:N2}"),
            new("Status", nameof(LoanObligationDto.FulfillmentStatus), 100),
            new("Timing", nameof(LoanObligationDto.TimingStatus), 90),
            new("Days past due", nameof(LoanObligationDto.DaysPastDue), 95),
            new("Prior expected", nameof(LoanObligationDto.PriorExpectedAmount), 110, "{0:N2}")
        ],
        "Loan due obligations",
        "No obligations in the window",
        "The selected loan has no projected obligation in the next 90 days, or its projection is unavailable (see the status above).");

    /// <summary>Overall state of the obligation read, including when it is unavailable or failed.</summary>
    public string ObligationsStatusText
    {
        get => _obligationsStatusText;
        private set => SetProperty(ref _obligationsStatusText, value);
    }

    /// <summary>Basis, attribution method, receipts not counted, reconciliation context and warnings.</summary>
    public string ObligationsDetailText
    {
        get => _obligationsDetailText;
        private set => SetProperty(ref _obligationsDetailText, value);
    }

    private void ClearObligations()
    {
        Obligations.Clear();
        UnattributedReceipts.Clear();
        ObligationsStatusText = "Select a loan to read its due obligations.";
        ObligationsDetailText = string.Empty;
    }

    internal async Task LoadObligationsAsync(Guid loanId, CancellationToken ct = default)
    {
        Obligations.Clear();
        UnattributedReceipts.Clear();
        ObligationsStatusText = "Loading due obligations.";
        ObligationsDetailText = string.Empty;
        try
        {
            var asOf = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var response = await _apiClient.GetWithResponseAsync<LoanObligationFulfillmentDto>(
                $"/api/loans/{loanId:D}/obligations?asOf={asOf}&horizonDays={ObligationHorizonDays}", ct).ConfigureAwait(false);
            var view = response.DataOrLoggedNull("Load loan due obligations");
            if (SelectedLoan?.LoanId != loanId)
                return;
            ApplyObligations(view);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            if (SelectedLoan?.LoanId == loanId)
                ApplyObligations(null);
        }
    }

    internal void ApplyObligations(LoanObligationFulfillmentDto? view)
    {
        Obligations.Clear();
        UnattributedReceipts.Clear();
        if (view is null)
        {
            // A failed read is not "nothing due".
            ObligationsStatusText = "Due obligations could not be loaded. Retry after the direct-lending API is reachable.";
            ObligationsDetailText = string.Empty;
            return;
        }

        foreach (var obligation in view.Obligations)
            Obligations.Add(obligation);
        foreach (var receipt in view.UnattributedReceipts)
            UnattributedReceipts.Add(receipt);
        ObligationsStatusText = BuildObligationsStatus(view);
        ObligationsDetailText = BuildObligationsDetail(view);
    }

    internal static string BuildObligationsStatus(LoanObligationFulfillmentDto view)
    {
        if (string.Equals(view.Status, "Unavailable", StringComparison.Ordinal))
            return $"Obligations unavailable. {view.StatusDetail}";
        var pastDue = view.Obligations.Count(static item => item.TimingStatus == "PastDue" && item.OutstandingAmount > 0m);
        var headline = pastDue == 0 ? "No past-due amount outstanding." : $"{pastDue} past-due obligation(s) outstanding.";
        return $"{headline} {view.StatusDetail}";
    }

    internal static string BuildObligationsDetail(LoanObligationFulfillmentDto view)
    {
        var lines = new List<string>();
        if (view.Basis is { } basis)
        {
            var priorText = view.PriorBasis is { } prior
                ? string.Create(CultureInfo.InvariantCulture, $" Compared with prior terms v{prior.LoanTermsVersion} (run {prior.ProjectionRunId:D}).")
                : string.Empty;
            lines.Add(string.Create(CultureInfo.InvariantCulture,
                $"Basis: projection run {basis.ProjectionRunId:D}, terms v{basis.LoanTermsVersion}, {basis.EngineVersion}.{priorText}"));
        }
        lines.Add(string.Create(CultureInfo.InvariantCulture, $"As of {view.AsOf:yyyy-MM-dd}. Receipts attributed oldest-due-first within component and currency ({view.AttributionMethod}); coverage for review, not a posting or reconciliation result."));
        foreach (var total in view.Totals)
        {
            var excessText = total.ExcessAmount > 0m
                ? string.Create(CultureInfo.InvariantCulture, $", received beyond expected {total.ExcessAmount:N2}.")
                : ".";
            lines.Add(string.Create(CultureInfo.InvariantCulture,
                $"{total.Component} {total.Currency}: expected {total.ExpectedAmount:N2}, covered {total.AttributedAmount:N2}, outstanding {total.OutstandingAmount:N2}, past due {total.PastDueOutstandingAmount:N2}{excessText}"));
        }
        foreach (var receipt in view.UnattributedReceipts)
            lines.Add(string.Create(CultureInfo.InvariantCulture,
                $"Not counted: {receipt.SettlementDate:yyyy-MM-dd} {receipt.Amount:N2} {receipt.Currency} ({receipt.Reason}) {receipt.ExternalRef ?? receipt.CashTransactionId.ToString("D")}."));
        foreach (var retired in view.RetiredObligations)
            lines.Add(string.Create(CultureInfo.InvariantCulture,
                $"No longer expected: {retired.FlowType} due {retired.DueDate:yyyy-MM-dd} {retired.ExpectedAmount:N2} {retired.Currency} (prior run)."));
        if (view.Reconciliation is { } reconciliation)
            lines.Add(string.Create(CultureInfo.InvariantCulture,
                $"Latest reconciliation run {reconciliation.ReconciliationRunId:D}: {reconciliation.MatchedCount} matched, {reconciliation.UnmatchedCount} unmatched, {reconciliation.OpenExceptionCount} open exception(s)."));
        lines.AddRange(view.Warnings);
        return string.Join(Environment.NewLine, lines);
    }
}
