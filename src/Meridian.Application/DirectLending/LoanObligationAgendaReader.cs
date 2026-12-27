using Meridian.Contracts.DirectLending;

namespace Meridian.Application.DirectLending;

/// <summary>
/// Composes the book-wide debt-service agenda from each loan's obligation fulfillment view
/// (<see cref="LoanObligationFulfillmentReader"/>). Every figure comes from that per-loan view, so
/// the agenda and a loan's own obligation panel cannot disagree. Read-only: it never requests a
/// projection, runs a reconciliation, opens a case or posts a journal.
/// </summary>
public static class LoanObligationAgendaReader
{
    /// <summary>Outstanding obligations due within this many calendar days are flagged as due soon.</summary>
    public const int DefaultDueSoonDays = 7;

    /// <summary>Upper bound on the due-soon window; it cannot exceed the agenda horizon either.</summary>
    public const int MaxDueSoonDays = 90;

    public static async Task<LoanObligationAgendaDto> ReadAsync(
        IDirectLendingService service, DateOnly asOf, int horizonDays, int dueSoonDays, DateTimeOffset generatedAt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(service);
        var portfolio = await service.GetPortfolioSummaryAsync(ct).ConfigureAwait(false);
        var loans = portfolio.Loans.DistinctBy(static loan => loan.LoanId).ToArray();
        var reads = new List<LoanRead>(loans.Length);
        foreach (var group in loans.Chunk(IDirectLendingBookEvidenceReader.LoansPerRead))
        {
            var evidence = await ReadGroupAsync(service, group, ct).ConfigureAwait(false);
            foreach (var loan in group)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var view = evidence is null
                        ? await LoanObligationFulfillmentReader.ReadAsync(service, loan.LoanId, asOf, horizonDays, generatedAt, ct).ConfigureAwait(false)
                        : evidence.TryGetValue(loan.LoanId, out var retained)
                            ? LoanObligationFulfillmentReader.Compose(retained, loan.LoanId, asOf, horizonDays, generatedAt)
                            : null;
                    reads.Add(new LoanRead(loan, view, Failed: false));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One loan that cannot be read must not hide the rest of the book, and must not read as "nothing due".
                    reads.Add(new LoanRead(loan, null, Failed: true));
                }
            }
        }

        return Compose(asOf, horizonDays, dueSoonDays, generatedAt, reads);
    }

    /// <summary>
    /// The group's evidence, or null when it has to be read loan by loan: either the service cannot
    /// read loans together, or one unreadable loan failed the shared read and must be isolated.
    /// </summary>
    private static async Task<IReadOnlyDictionary<Guid, LoanObligationEvidence>?> ReadGroupAsync(
        IDirectLendingService service, IReadOnlyList<LoanSummaryDto> loans, CancellationToken ct)
    {
        if (service is not IDirectLendingBookEvidenceReader reader)
            return null;
        try
        {
            return await reader.ReadObligationEvidenceAsync(loans.Select(static loan => loan.LoanId).ToArray(), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>One loan and the outcome of reading its obligation view.</summary>
    public sealed record LoanRead(LoanSummaryDto Loan, LoanObligationFulfillmentDto? View, bool Failed);

    /// <summary>Places each loan's obligations on one agenda. Pure: the same reads always give the same agenda.</summary>
    public static LoanObligationAgendaDto Compose(
        DateOnly asOf, int horizonDays, int dueSoonDays, DateTimeOffset generatedAt, IReadOnlyList<LoanRead> reads)
    {
        ArgumentNullException.ThrowIfNull(reads);
        if (horizonDays is < 0 or > DirectLendingServicingScheduleSupport.MaxPreviewDays)
            throw new ArgumentOutOfRangeException(nameof(horizonDays), "The horizon must be between 0 and 3660 calendar days.");
        if (dueSoonDays is < 0 or > MaxDueSoonDays)
            throw new ArgumentOutOfRangeException(nameof(dueSoonDays), $"The due-soon window must be between 0 and {MaxDueSoonDays} calendar days.");

        dueSoonDays = Math.Min(dueSoonDays, horizonDays);
        var items = new List<LoanObligationAgendaItemDto>();
        var loans = new List<LoanObligationAgendaLoanDto>();
        var totalsSource = new List<(Guid LoanId, LoanObligationComponentTotalDto Total)>();
        foreach (var read in reads.OrderBy(static read => read.Loan.FacilityName, StringComparer.Ordinal).ThenBy(static read => read.Loan.LoanId))
        {
            var loan = read.Loan;
            var view = read.View;
            if (read.Failed || view is null)
            {
                loans.Add(new(loan.LoanId, loan.FacilityName, loan.Status.ToString(), read.Failed ? "ReadFailed" : "Unavailable",
                    read.Failed
                        ? "The loan's obligation view could not be read. Its obligations are not on this agenda and are not counted as zero."
                        : "The loan was not found when its obligations were read.",
                    null, 0, 0, 0, 0, 0, null, []));
                continue;
            }

            foreach (var obligation in view.Obligations)
            {
                items.Add(new(loan.LoanId, view.FacilityName ?? loan.FacilityName, view.Basis!.ProjectionRunId, view.Basis.LoanTermsVersion,
                    obligation.ProjectedCashFlowId, obligation.FlowSequenceNumber, obligation.FlowType, obligation.Component, obligation.DueDate,
                    obligation.Currency, obligation.ExpectedAmount, obligation.AttributedAmount, obligation.OutstandingAmount,
                    obligation.FulfillmentStatus, obligation.TimingStatus, obligation.DaysPastDue, obligation.DaysLate,
                    obligation.PriorExpectedAmount, obligation.Receipts.Count, Attention(obligation, asOf, dueSoonDays)));
            }

            totalsSource.AddRange(view.Totals.Select(total => (loan.LoanId, total)));
            loans.Add(new(loan.LoanId, view.FacilityName ?? loan.FacilityName, loan.Status.ToString(), view.Status, view.StatusDetail, view.Basis,
                view.Obligations.Count,
                view.Obligations.Count(static item => item.TimingStatus == "PastDue" && item.OutstandingAmount > 0m),
                view.UnattributedReceipts.Count,
                view.UnattributedReceipts.Count(static item => item.Reason == "PossibleDuplicate"),
                view.RetiredObligations.Count,
                view.Reconciliation,
                view.Warnings));
        }

        var totals = totalsSource
            .GroupBy(static pair => (pair.Total.Component, pair.Total.Currency))
            .OrderBy(static group => group.Key.Currency, StringComparer.Ordinal).ThenBy(static group => group.Key.Component, StringComparer.Ordinal)
            .Select(static group => new LoanObligationAgendaTotalDto(group.Key.Component, group.Key.Currency,
                group.Select(static pair => pair.LoanId).Distinct().Count(),
                group.Sum(static pair => pair.Total.ObligationCount),
                group.Sum(static pair => pair.Total.ExpectedAmount),
                group.Sum(static pair => pair.Total.AttributedAmount),
                group.Sum(static pair => pair.Total.OutstandingAmount),
                group.Sum(static pair => pair.Total.PastDueOutstandingAmount),
                group.Sum(static pair => pair.Total.ExcessAmount)))
            .ToArray();

        var ordered = items
            .OrderBy(static item => item.DueDate)
            .ThenBy(static item => AttentionRank(item.Attention))
            .ThenBy(static item => item.FacilityName, StringComparer.Ordinal)
            .ThenBy(static item => item.LoanId)
            .ThenBy(static item => item.FlowSequenceNumber)
            .ThenBy(static item => item.ProjectedCashFlowId)
            .ToArray();

        var warnings = new List<string>();
        var unavailable = loans.Where(static loan => loan.ViewStatus is "Unavailable" or "ReadFailed").ToArray();
        var partial = loans.Count(static loan => loan.ViewStatus == "Partial");
        if (unavailable.Length > 0)
            warnings.Add($"{unavailable.Length} loan(s) have no established obligations on this agenda: {string.Join(", ", unavailable.Select(static loan => loan.FacilityName ?? loan.LoanId.ToString("D")))}. Their absence is not zero.");
        if (partial > 0)
            warnings.Add($"{partial} loan(s) carry warnings on their obligation view. Open the loan to review them.");
        var duplicates = loans.Sum(static loan => loan.PossibleDuplicateReceiptCount);
        if (duplicates > 0)
            warnings.Add($"{duplicates} receipt(s) look like repeated intake and cover no obligation until reviewed.");

        var status = loans.Count == 0 ? "Current"
            : unavailable.Length == loans.Count ? "Unavailable"
            : unavailable.Length > 0 || partial > 0 ? "Partial"
            : "Current";
        var pastDue = ordered.Count(static item => item.Attention == "PastDue");
        var dueSoon = ordered.Count(static item => item.Attention is "DueToday" or "DueSoon");
        var detail = loans.Count == 0
            ? "No loan is in the book."
            : status == "Unavailable"
                ? "No loan's obligations could be established. Request a projection on a loan before its obligations appear here."
                : $"{ordered.Length} obligation(s) across {loans.Count - unavailable.Length} of {loans.Count} loan(s); {pastDue} past due and {dueSoon} due within {dueSoonDays} day(s) with an amount outstanding.";

        return new(asOf, horizonDays, dueSoonDays, status, detail, LoanCashReconciliation.FulfillmentAttributionMethod,
            ordered, totals, loans, warnings, generatedAt);
    }

    private static string Attention(LoanObligationDto obligation, DateOnly asOf, int dueSoonDays)
    {
        if (obligation.FulfillmentStatus == "Fulfilled")
            return "Covered";
        if (obligation.OutstandingAmount <= 0m)
            return "Scheduled";
        return obligation.TimingStatus switch
        {
            "PastDue" => "PastDue",
            "DueToday" => "DueToday",
            _ when obligation.DueDate.DayNumber - asOf.DayNumber <= dueSoonDays => "DueSoon",
            _ => "Scheduled"
        };
    }

    private static int AttentionRank(string attention) => attention switch
    {
        "PastDue" => 0,
        "DueToday" => 1,
        "DueSoon" => 2,
        "Scheduled" => 3,
        _ => 4
    };
}
