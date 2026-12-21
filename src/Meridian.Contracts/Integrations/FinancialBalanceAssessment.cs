using System.Text.Json.Serialization;
using Meridian.Contracts.FundStructure;

namespace Meridian.Contracts.Integrations;

[JsonConverter(typeof(JsonStringEnumConverter<FinancialBalanceReason>))]
public enum FinancialBalanceReason
{
    Compared, MissingOpening, MissingClosing, MissingTerminalBalance, ConflictingStatements, IncompleteStatement,
    ExcludedActivity, InvalidActivity, MissingCoverage
}

/// <summary>Independent, versioned evidence for one adjacent pair of booked bank closes.</summary>
public sealed record FinancialBalanceAssessment(
    Guid AssessmentId, Guid? PreviousAssessmentId, DateTimeOffset RecordedAt,
    long CheckpointVersion, Guid FeedReceiptId, int? OpeningRevision, int? ClosingRevision,
    int MovementCount, string EvidenceDigest, FinancialBalanceReason Reason, FinancialControlTotal Control);

/// <summary>Use exact signed millionths for the entire calculation, including the comparison to the bank.</summary>
public static class FinancialBalanceControl
{
    private const int Scale = 1_000_000;

    public static FinancialControlTotal Compare(Guid accountId, string currency, DateOnly? from, DateOnly? through,
        decimal? opening, decimal? observed, IEnumerable<decimal> providerAmounts,
        Guid? openingBatchId, Guid? closingBatchId, bool comparable = true)
    {
        Int128 credits = 0, debits = 0;
        foreach (var amount in providerAmounts)
        {
            var units = Units(amount);
            if (units < 0)
                credits -= units;
            else
                debits += units;
        }

        decimal? expected = null, variance = null;
        if (comparable && opening.HasValue && observed.HasValue && from <= through)
        {
            var expectedUnits = Units(opening.Value) + credits - debits;
            expected = Exact(expectedUnits);
            variance = Exact(Units(observed.Value) - expectedUnits);
        }

        var status = variance switch
        {
            null => FinancialVerification.Unavailable,
            0 => FinancialVerification.Verified,
            _ => FinancialVerification.Variance
        };
        return new(accountId, currency, from, through, opening, Exact(credits), Exact(debits), observed, expected,
            variance, status, openingBatchId, closingBatchId);
    }

    private static Int128 Units(decimal amount) => BankStatementLineDto.CanRetainAmount(amount)
        ? (Int128)(amount * Scale) : throw new InvalidDataException("The bank amount cannot be retained exactly.");

    private static decimal Exact(Int128 units)
    {
        var whole = (decimal)(units / Scale);
        var fraction = (decimal)(units % Scale) / Scale;
        var result = whole + fraction;
        return result - whole == fraction ? result :
            throw new InvalidDataException("The financial control total cannot be represented exactly.");
    }
}
