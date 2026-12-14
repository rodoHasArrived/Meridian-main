using System.Globalization;
using Meridian.Contracts.Workstation;

namespace Meridian.FinancialOperations.Reconciliation.CashTransfers;

/// <summary>
/// Turns one traced transfer an operator chose to raise into a reconciliation case.
/// <para>
/// The case states what two institutions reported and nothing else: it carries no proposed
/// journal, and raising it posts and adjusts nothing. A transfer with both legs on or before the
/// as-of date is not a difference and cannot be raised.
/// </para>
/// <para>
/// The trace knows external accounts, not ledger books or accounting periods, so a case carries
/// neither. The queue's closed-period lock, which is keyed on them, does not apply to these cases.
/// </para>
/// </summary>
public static class CashTransferCaseFactory
{
    public const string SourceType = "CashTransferTrace";
    public const string SourceSystem = "cash-transfer-trace/v1";

    /// <returns><c>null</c> when the transfer is complete and there is nothing to raise.</returns>
    public static ReconciliationBreakQueueItem? Create(
        CashTransferTraceItemDto transfer,
        DateOnly asOfDate,
        string tenantId,
        string companyId,
        DateTimeOffset observedAt,
        string raisedBy,
        int windowDays)
    {
        ArgumentNullException.ThrowIfNull(transfer);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(companyId);
        ArgumentException.ThrowIfNullOrWhiteSpace(raisedBy);
        if (transfer.Status == CashTransferTraceStatus.Completed)
            return null;

        var observed = (transfer.Outflow ?? transfer.Inflow)!;
        var amount = string.Create(CultureInfo.InvariantCulture, $"{transfer.Amount} {transfer.Currency}");
        var asOf = asOfDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var isTiming = transfer.Status is CashTransferTraceStatus.InTransit or CashTransferTraceStatus.ReceivedAhead;

        // A timing difference belongs to the date it straddles; the other conditions describe the
        // transfer itself and are the same case whatever date it is viewed from.
        var identity = isTiming
            ? new[] { tenantId, companyId, transfer.FundId.ToString("D"), transfer.TransferKey, asOf }
            : [tenantId, companyId, transfer.FundId.ToString("D"), transfer.TransferKey];

        var (category, reason, variance, action) = transfer.Status switch
        {
            // Balances at the date are short by the amount in transit, and long by an amount
            // received before it was sent.
            CashTransferTraceStatus.InTransit => (
                ReconciliationBreakCategory.TimingMismatch,
                $"{amount} was in transit at {asOf}: out of {transfer.Outflow!.AccountName} on {Date(transfer.Outflow.BookingDate)}, into {transfer.Inflow!.AccountName} on {Date(transfer.Inflow.BookingDate)}.",
                -transfer.Amount,
                "Record the amount as cash in transit at the as-of date, or confirm it is already reflected."),
            CashTransferTraceStatus.ReceivedAhead => (
                ReconciliationBreakCategory.TimingMismatch,
                $"{amount} was received before it was sent at {asOf}: into {transfer.Inflow!.AccountName} on {Date(transfer.Inflow.BookingDate)}, out of {transfer.Outflow!.AccountName} on {Date(transfer.Outflow.BookingDate)}.",
                transfer.Amount,
                "Confirm the amount is not counted in both accounts at the as-of date."),
            CashTransferTraceStatus.Ambiguous => (
                ReconciliationBreakCategory.PartialMatch,
                $"{amount} {Direction(observed)} {observed.AccountName} on {Date(observed.BookingDate)} fits {transfer.CandidateCount ?? 0} movements in other accounts and none was chosen.",
                observed.Amount,
                "Compare references on the source statements and identify the other side."),
            CashTransferTraceStatus.AwaitingEvidence => (
                ReconciliationBreakCategory.MissingExternalStatementCoverage,
                $"{amount} {Direction(observed)} {observed.AccountName} on {Date(observed.BookingDate)}; another account's statement does not yet cover the days the other side could appear.",
                observed.Amount,
                "Import the missing statement, then trace the transfer again."),
            _ => (
                ReconciliationBreakCategory.MissingCashCoverage,
                $"{amount} {Direction(observed)} {observed.AccountName} on {Date(observed.BookingDate)} and no other account of the fund reported the other side.",
                observed.Amount,
                "Confirm who the other party is; if it is an account of the fund, connect or import it.")
        };

        var evidence = new[] { transfer.Outflow?.Evidence, transfer.Inflow?.Evidence }
            .Where(static link => !string.IsNullOrWhiteSpace(link))
            .Select(static link => link!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var parties = transfer.Outflow is not null && transfer.Inflow is not null
            ? $"{transfer.Outflow.AccountName} to {transfer.Inflow.AccountName}"
            : observed.AccountName;

        return new ReconciliationBreakQueueItem(
            ReconciliationMatchKernel.CreateDeterministicId("cash-transfer", identity),
            $"cash-transfers:{asOf}",
            $"Transfer between accounts: {parties}",
            category,
            ReconciliationBreakQueueStatus.Open,
            variance,
            reason,
            null,
            observedAt,
            observedAt,
            FundAccountId: observed.FundAccountId.ToString("D"),
            ExplainabilitySummary: string.Create(
                CultureInfo.InvariantCulture,
                $"{transfer.Note} Raised by {raisedBy.Trim()} from the transfer trace at {asOf}, matching legs booked within {windowDays} days. Amounts are what each institution reported, in {transfer.Currency}; nothing was converted or posted."),
            RecommendedAction: action,
            EvidenceLinks: evidence,
            EvidenceCount: evidence.Length,
            SourceType: SourceType,
            SourceSystem: SourceSystem,
            SourceReference: transfer.TransferKey,
            AsOfDate: asOfDate,
            Measures:
            [
                new ReconciliationBreakMeasureDto(
                    ReconciliationBreakMeasureKindDto.Value,
                    // For a timing difference the comparison is at the as-of date: what had left
                    // against what had arrived by then. Otherwise it is one leg against the other.
                    Expected: transfer.Status == CashTransferTraceStatus.ReceivedAhead ? 0m
                        : transfer.Outflow is null ? null : Math.Abs(transfer.Outflow.Amount),
                    Actual: transfer.Status == CashTransferTraceStatus.InTransit ? 0m
                        : transfer.Inflow is null ? null : Math.Abs(transfer.Inflow.Amount),
                    Variance: variance,
                    Tolerance: null,
                    Unit: transfer.Currency,
                    UnavailableReason: transfer.Outflow is null
                        ? "The sending side was not observed."
                        : transfer.Inflow is null ? "The receiving side was not observed." : null)
            ])
        {
            TenantId = tenantId.Trim(),
            CompanyId = companyId.Trim(),
            FundProfileId = transfer.FundId.ToString("D")
        };
    }

    private static string Direction(CashTransferLegDto leg) => leg.Amount < 0m ? "left" : "reached";

    private static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
