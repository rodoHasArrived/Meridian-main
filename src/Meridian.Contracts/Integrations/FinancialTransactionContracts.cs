using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;

namespace Meridian.Contracts.Integrations;

[JsonConverter(typeof(JsonStringEnumConverter<FinancialOperation>))]
public enum FinancialOperation { Added, Modified, Removed, Superseded }

/// <summary>
/// Bank activity uses debit-positive amounts. The source converts the provider's convention once,
/// without rounding, guessing a currency or treating pending transactions as cash.
/// </summary>
public sealed record FinancialObservation(
    string ExternalAccountId, string TransactionId, FinancialOperation Operation, DateOnly? BookingDate = null,
    DateOnly? AuthorizedDate = null, decimal? ProviderAmount = null, string? Currency = null, bool? Pending = null,
    string? PendingTransactionId = null, string? Description = null, string? Kind = null, string? IssueCode = null)
{
    [JsonIgnore]
    public bool IsPosted => Operation is FinancialOperation.Added or FinancialOperation.Modified
        && Pending == false && IssueCode is null;
}

public sealed record FinancialTransactionRevision(
    string SourceKey, Guid AccountId, int Revision, FinancialObservation Observation,
    Guid LineId, DateOnly? PreviousDate, int SourceOrdinal);

public sealed record FinancialRevisionSummary(Guid AccountId, int Revision, FinancialOperation Operation,
    DateOnly? PreviousDate, DateOnly? BookingDate, string? Currency, [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? CashMovement);

public sealed record FinancialSyncPage(
    FinancialSyncPageEvidence Evidence, IReadOnlyList<FinancialObservation> Records, [property: JsonIgnore] string NextCursor)
{
    public static FinancialSyncPage Create(int attempt, int ordinal, string? requestId, bool hasMore,
        IReadOnlyList<FinancialObservation> records, string cursor)
    {
        var digest = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new { hasMore, records, cursor }));
        return new(new(attempt, ordinal, requestId, records.Count, hasMore, digest), records, cursor);
    }

    public bool MatchesDigest() => Evidence.Digest == Create(Evidence.Attempt, Evidence.Ordinal, Evidence.RequestId,
        Evidence.HasMore, Records, NextCursor).Evidence.Digest;

    public override string ToString() => $"Attempt {Evidence.Attempt}, page {Evidence.Ordinal}, rows {Records.Count}";
}
