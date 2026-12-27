using System.Text.Json.Serialization;

namespace Meridian.Contracts.Integrations;

[JsonConverter(typeof(JsonStringEnumConverter<FinancialVerification>))]
public enum FinancialVerification { Unavailable, Verified, Variance }

[JsonConverter(typeof(JsonStringEnumConverter<FinancialReviewAction>))]
public enum FinancialReviewAction { Revalidate, Exclude, AcknowledgeVariance }

public sealed record FinancialImportCounts(int Received = 0, int Accepted = 0, int Duplicates = 0,
    int Quarantined = 0, int Excluded = 0, int Pending = 0, int Removed = 0, int Posted = 0)
{
    [JsonIgnore]
    public bool Balanced => Received == (long)Accepted + Duplicates + Quarantined + Excluded
        && new[] { Received, Accepted, Duplicates, Quarantined, Excluded, Pending, Removed, Posted }.All(n => n >= 0);
}

public sealed record FinancialImportIssue(Guid IssueId, int SourceOrdinal, Guid? AccountId,
    string Code, bool Blocking, string? Currency = null, bool Resolved = false);

public sealed record FinancialReviewDecision(Guid IssueId, FinancialReviewAction Action,
    string Actor, string Reason, DateTimeOffset DecidedAt);

[JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
public sealed record FinancialControlTotal(Guid AccountId, string Currency, DateOnly? From, DateOnly? Through,
    decimal? Opening, decimal Inflows, decimal Outflows, decimal? ObservedClosing,
    decimal? ExpectedClosing, decimal? Variance, FinancialVerification Verification,
    Guid? OpeningBatchId = null, Guid? ClosingBatchId = null);

public sealed record FinancialImportPlan(
    IReadOnlyList<FinancialTransactionRevision> Revisions, FinancialImportCounts Counts,
    IReadOnlyList<FinancialImportIssue> Issues, IReadOnlyList<FinancialControlTotal> Controls,
    FinancialVerification Verification);
