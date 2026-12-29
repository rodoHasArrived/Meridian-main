using System.Text.Json.Serialization;

namespace Meridian.Contracts.Integrations;

public sealed record FinancialActivityChange(Guid LineId, int Revision, [property: JsonRequired] FinancialOperation Operation);

/// <summary>The unversioned original publication is version one. No credentials or bank descriptions travel here.</summary>
public sealed record FinancialActivityChanged(
    Guid RunId, Guid ReceiptId, Guid AccountId, string Currency, IReadOnlyList<DateOnly> AffectedDates,
    bool ReconciliationReviewRequired, IReadOnlyList<FinancialActivityChange> Changes)
{
    [JsonRequired]
    public string Event { get; init; } = nameof(FinancialActivityChanged);
    public int SchemaVersion { get; init; } = 1;
}

public sealed record FinancialActivityClaim(Guid ReceiptId, Guid AccountId, string Currency, Guid ClaimId,
    int Attempt, DateTimeOffset ExpiresAt);

public sealed record FinancialDeliveryHealth(long Outstanding, long Exhausted, long PendingReviewDates,
    Guid? SuggestedRunId = null);

public sealed record FinancialDeliveryFailure(Guid AccountId, string Currency, int Cycle, string Code, int Attempts);
public sealed record FinancialDeliveryRetry(Guid AccountId, string Currency, int Cycle, string Reason);
