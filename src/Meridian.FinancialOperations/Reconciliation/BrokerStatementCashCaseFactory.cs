using System.Globalization;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// Turns one open broker cash finding an operator chose to raise into a reconciliation case, from the
/// retained review alone.
/// <para>
/// The case states what the statement and the broker each reported. Raising it posts and adjusts
/// nothing. Only a difference between two amounts in one currency can later take an adjusting journal
/// draft: a side that was not observed, or that is in another currency, is recorded as unavailable and
/// never as zero.
/// </para>
/// </summary>
public static class BrokerStatementCashCaseFactory
{
    public const string SourceType = "broker-statement-cash";
    public const string SourceSystem = "broker-statement-cash/v1";

    /// <summary>One finding is one case, whichever later review reports it again.</summary>
    public static string CaseId(BrokerCashScope scope, string rowId)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(rowId);
        return ReconciliationMatchKernel.CreateDeterministicId("broker-cash",
            [scope.TenantId.ToUpperInvariant(), scope.CompanyId.ToUpperInvariant(), scope.Run.RunId, rowId]);
    }

    /// <summary>The case's link back to the exact finding: run, review and row.</summary>
    public static string EvidenceLink(string runId, string reviewId, string rowId) =>
        $"broker-statement-cash://{Uri.EscapeDataString(runId)}/{Uri.EscapeDataString(reviewId)}/{Uri.EscapeDataString(rowId)}";

    /// <returns><c>null</c> when the finding matched and there is nothing to raise.</returns>
    public static ReconciliationBreakQueueItem? Create(BrokerCashScope scope, BrokerStatementCashReviewDto review,
        BrokerStatementCashRowDto row, DateTimeOffset raisedAt, string raisedBy)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(row);
        ArgumentException.ThrowIfNullOrWhiteSpace(raisedBy);
        if (row.Classification == "Matched")
            return null;

        var run = scope.Run;
        var statement = row.Statement;
        var broker = row.Broker;
        var observed = statement ?? broker ?? throw new ArgumentException("A finding holds at least one observed entry.", nameof(row));
        var difference = statement is not null && broker is not null && statement.Currency == broker.Currency
            ? row.BrokerMinusStatement : null;
        var sameCurrency = statement is null || broker is null || statement.Currency == broker.Currency;
        var link = EvidenceLink(run.RunId, review.Summary.ReviewId, row.RowId);

        return new ReconciliationBreakQueueItem(
            CaseId(scope, row.RowId),
            run.RunId,
            "Broker cash against statement",
            (statement, broker) switch
            {
                (null, _) => ReconciliationBreakCategory.MissingExternalStatementCoverage,
                (_, null) => ReconciliationBreakCategory.MissingCashCoverage,
                _ when difference == 0m => ReconciliationBreakCategory.TimingMismatch,
                _ => ReconciliationBreakCategory.CashMismatch
            },
            ReconciliationBreakQueueStatus.Open,
            // Without a difference the queue still ranks the case by the amount in question. The typed
            // measures below say that the difference itself is unavailable.
            difference ?? observed.Amount,
            Describe(statement, broker, difference),
            null,
            raisedAt,
            raisedAt,
            FundAccountId: run.FundAccountId.ToString("D"),
            ExplainabilitySummary: string.Create(CultureInfo.InvariantCulture,
                $"{row.MatchBasis}. Raised by {raisedBy.Trim()} from the broker cash review of {review.Summary.CreatedAtUtc:yyyy-MM-dd HH:mm} UTC. Amounts are what each source reported; nothing was converted or posted. Statement file {review.StatementHash}, broker delivery {review.BrokerHash}."),
            RecommendedAction: string.IsNullOrWhiteSpace(row.NextAction) ? "Compare the two source entries before correcting the books." : row.NextAction,
            EvidenceLinks: [link],
            EvidenceCount: 1,
            SourceType: SourceType,
            SourceSystem: SourceSystem,
            SourceReference: link,
            SourceImportId: run.RunId,
            SourceBreakId: row.RowId,
            LedgerBookId: run.LedgerBookId,
            Measures: sameCurrency
                ? [new ReconciliationBreakMeasureDto(ReconciliationBreakMeasureKindDto.Value, statement?.Amount, broker?.Amount,
                    difference, null, observed.Currency, difference is not null ? null
                        : statement is null ? "The statement has no matching entry."
                        : broker is null ? "The broker reported no matching entry."
                        : "The two entries could not be compared.")]
                :
                [
                    new ReconciliationBreakMeasureDto(ReconciliationBreakMeasureKindDto.Value, statement!.Amount, null, null, null,
                        statement.Currency, "The broker reported this entry in another currency."),
                    new ReconciliationBreakMeasureDto(ReconciliationBreakMeasureKindDto.Value, null, broker!.Amount, null, null,
                        broker.Currency, "The statement shows this entry in another currency.")
                ],
            AccountingPeriodId: run.AccountingPeriodId.ToString("D"),
            AsOfDate: run.AsOfDate)
        {
            TenantId = scope.TenantId,
            CompanyId = scope.CompanyId,
            FundProfileId = run.FundProfileId
        };
    }

    private static string Describe(BrokerStatementCashLegDto? statement, BrokerStatementCashLegDto? broker, decimal? difference)
    {
        var shown = (statement, broker) switch
        {
            ({ } left, { } right) => $"The statement shows {Leg(left)}; the broker shows {Leg(right)}.",
            ({ } left, null) => $"The statement shows {Leg(left)}; the broker reported no matching entry.",
            _ => $"The broker shows {Leg(broker!)}; the statement has no matching entry."
        };
        return difference is { } amount && amount != 0m
            ? string.Create(CultureInfo.InvariantCulture, $"{shown} Broker minus statement is {amount} {statement!.Currency}.")
            : shown;
    }

    private static string Leg(BrokerStatementCashLegDto leg) => string.Create(CultureInfo.InvariantCulture,
        $"{leg.Amount} {(leg.Currency.Length == 0 ? "(currency unknown)" : leg.Currency)} for {leg.ActivityType} on {leg.Date:yyyy-MM-dd}");
}
