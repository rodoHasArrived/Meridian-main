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

    /// <summary>
    /// The case raised for this row, whichever review reports it. A row's ID covers both entries, so it
    /// changes when the other side arrives or changes; the statement row or broker reference does not.
    /// An open case for that entry stands for it even when the review now reads differently. A closed case
    /// stands only for the reading it was raised from, so a new difference can still be raised.
    /// </summary>
    public static ReconciliationBreakQueueItem? FindCase(IEnumerable<ReconciliationBreakQueueItem> cases, string runId,
        BrokerStatementCashReviewDto review, BrokerStatementCashRowDto row)
    {
        ArgumentNullException.ThrowIfNull(cases);
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(row);
        if (row.Classification == "Matched")
            return null;
        var owned = cases.Where(item => item.SourceType == SourceType && item.SourceImportId == runId)
            .OrderBy(item => item.DetectedAt).ThenBy(item => item.BreakId, StringComparer.Ordinal).ToArray();
        if (owned.Length == 0)
            return null;
        var exact = owned.Where(item => IsRaisedFrom(item, row)).ToArray();
        if (exact.FirstOrDefault(IsOpen) is { } current)
            return current;

        // Entries that share a broker reference may pair or split between reviews. A case that still
        // describes another row of this review belongs to that row.
        var readings = review.Rows.Select(Reading).ToHashSet(StringComparer.Ordinal);
        var subjects = Subjects(review, row).ToHashSet(StringComparer.Ordinal);
        return owned.FirstOrDefault(item => IsOpen(item) && item.SourceBreakId is { } subject && subjects.Contains(subject)
            && !readings.Contains(item.SourceFingerprint ?? string.Empty)) ?? exact.FirstOrDefault();
    }

    /// <summary>True when the case was raised from exactly this reading of the entry.</summary>
    public static bool IsRaisedFrom(ReconciliationBreakQueueItem item, BrokerStatementCashRowDto row)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(row);
        return item.SourceFingerprint == Reading(row);
    }

    private static bool IsOpen(ReconciliationBreakQueueItem item) =>
        item.Status is ReconciliationBreakQueueStatus.Open or ReconciliationBreakQueueStatus.InReview;

    private static string Reading(BrokerStatementCashRowDto row) => $"{row.RowId}:{row.Classification}";

    /// <summary>What the row is about: the statement's source row when there is one, otherwise the broker's reference.</summary>
    private static string Subject(BrokerStatementCashRowDto row) => row switch
    {
        { Statement.SourceRow: { } number } => string.Create(CultureInfo.InvariantCulture, $"statement-row:{number}"),
        { Broker.TransactionId: { } reference } => $"broker-reference:{reference}",
        _ => $"finding:{row.RowId}"
    };

    private static IEnumerable<string> Subjects(BrokerStatementCashReviewDto review, BrokerStatementCashRowDto row)
    {
        yield return Subject(row);
        if (row.Broker?.TransactionId is not { } reference)
            yield break;
        yield return $"broker-reference:{reference}";
        foreach (var sibling in review.Rows.Where(item => item.Statement?.TransactionId == reference))
            yield return Subject(sibling);
    }

    private static string CaseId(BrokerCashScope scope, params string[] identity) =>
        ReconciliationMatchKernel.CreateDeterministicId("broker-cash",
            [scope.TenantId.ToUpperInvariant(), scope.CompanyId.ToUpperInvariant(), scope.Run.RunId, .. identity]);

    /// <summary>The case's link back to the exact finding: run, review and row.</summary>
    public static string EvidenceLink(string runId, string reviewId, string rowId) =>
        $"broker-statement-cash://{Uri.EscapeDataString(runId)}/{Uri.EscapeDataString(reviewId)}/{Uri.EscapeDataString(rowId)}";

    /// <param name="isTaken">Says whether a case ID is already used, by a closed case or by another entry with the same reference.</param>
    /// <returns><c>null</c> when the finding matched and there is nothing to raise.</returns>
    public static ReconciliationBreakQueueItem? Create(BrokerCashScope scope, BrokerStatementCashReviewDto review,
        BrokerStatementCashRowDto row, DateTimeOffset raisedAt, string raisedBy,
        Func<string, bool>? isTaken = null)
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
        var (category, finding) = Explain(row, difference);
        var link = EvidenceLink(run.RunId, review.Summary.ReviewId, row.RowId);
        var subject = Subject(row);
        var caseId = CaseId(scope, subject);
        if (isTaken?.Invoke(caseId) == true)
            caseId = CaseId(scope, subject, Reading(row));

        return new ReconciliationBreakQueueItem(
            caseId,
            run.RunId,
            "Broker cash against statement",
            category,
            ReconciliationBreakQueueStatus.Open,
            // Without a difference the queue still ranks the case by the amount in question. The typed
            // measures below say that the difference itself is unavailable.
            difference ?? observed.Amount,
            $"{Shown(statement, broker)} {finding}",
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
            SourceBreakId: subject,
            SourceFingerprint: Reading(row),
            LedgerBookId: run.LedgerBookId,
            Measures: sameCurrency
                ? [new ReconciliationBreakMeasureDto(ReconciliationBreakMeasureKindDto.Value, statement?.Amount, broker?.Amount,
                    difference, null, observed.Currency, difference is null ? finding : null)]
                :
                [
                    new ReconciliationBreakMeasureDto(ReconciliationBreakMeasureKindDto.Value, statement!.Amount, null, null, null,
                        statement.Currency, finding),
                    new ReconciliationBreakMeasureDto(ReconciliationBreakMeasureKindDto.Value, null, broker!.Amount, null, null,
                        broker.Currency, finding)
                ],
            AccountingPeriodId: run.AccountingPeriodId.ToString("D"),
            AsOfDate: run.AsOfDate)
        {
            TenantId = scope.TenantId,
            CompanyId = scope.CompanyId,
            FundProfileId = run.FundProfileId
        };
    }

    /// <summary>
    /// What the review established, and no more. One entry alone does not mean the other side reported
    /// nothing: the entry may have several candidates, or may never have been compared.
    /// </summary>
    private static (ReconciliationBreakCategory Category, string Finding) Explain(
        BrokerStatementCashRowDto row, decimal? difference)
    {
        var amount = difference is { } value
            ? string.Create(CultureInfo.InvariantCulture, $"Broker minus statement is {value} {row.Statement!.Currency}.") : null;
        return row.Classification switch
        {
            "StatementOnly" => (ReconciliationBreakCategory.MissingCashCoverage, "The broker reported no matching entry."),
            "BrokerOnly" => (ReconciliationBreakCategory.MissingExternalStatementCoverage, "The statement has no matching entry."),
            "Ambiguous" => (ReconciliationBreakCategory.PartialMatch,
                "More than one entry shares its reference or details, and none was chosen."),
            "OutsidePeriod" => (ReconciliationBreakCategory.TimingMismatch,
                "Its date is outside the statement period, so it was not compared."),
            "CurrencyMismatch" => (ReconciliationBreakCategory.CashMismatch,
                "The two entries are in different currencies, so the amounts were not compared."),
            "IdentityConflict" => (ReconciliationBreakCategory.ClassificationGap,
                "The entries share a reference but differ in type or symbol, so the amounts were not compared."),
            "UnverifiedAmount" => (ReconciliationBreakCategory.ClassificationGap,
                "An amount of zero was reported and is not confirmed, so the amounts were not compared."),
            "UnverifiedFee" => (ReconciliationBreakCategory.ClassificationGap,
                "The amounts and dates agree. The fee the statement shows separately is not confirmed."),
            "UnverifiedType" => (ReconciliationBreakCategory.ClassificationGap,
                "The amounts and dates agree. The statement does not say what kind of transaction this is."),
            "TimingDifference" => (ReconciliationBreakCategory.TimingMismatch, "The amounts agree and the dates differ."),
            "AmountDifference" or "FeeDiscrepancy" when amount is not null => (ReconciliationBreakCategory.CashMismatch, amount),
            _ => (ReconciliationBreakCategory.ClassificationGap, "The evidence was not enough to compare this entry.")
        };
    }

    private static string Shown(BrokerStatementCashLegDto? statement, BrokerStatementCashLegDto? broker) => (statement, broker) switch
    {
        ({ } left, { } right) => $"The statement shows {Leg(left)}; the broker shows {Leg(right)}.",
        ({ } left, null) => $"The statement shows {Leg(left)}.",
        _ => $"The broker shows {Leg(broker!)}."
    };

    private static string Leg(BrokerStatementCashLegDto leg) => string.Create(CultureInfo.InvariantCulture,
        $"{leg.Amount} {(leg.Currency.Length == 0 ? "(currency unknown)" : leg.Currency)} for {leg.ActivityType} on {leg.Date:yyyy-MM-dd}");
}
