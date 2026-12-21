using System.Text.Json.Serialization;

namespace Meridian.Contracts.Integrations;

[JsonConverter(typeof(JsonStringEnumConverter<FinancialOperation>))]
public enum FinancialOperation { Added, Modified, Removed, Superseded }

/// <summary>Provider-native evidence. Cash movement is derived only for booked bank activity.</summary>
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
    DateOnly? PreviousDate, DateOnly? BookingDate, string? Currency, decimal? CashMovement);

public sealed record FinancialSyncPage(
    FinancialSyncPageEvidence Evidence, IReadOnlyList<FinancialObservation> Records, [property: JsonIgnore] string NextCursor)
{
    public override string ToString() => $"Attempt {Evidence.Attempt}, page {Evidence.Ordinal}, rows {Records.Count}";
}
