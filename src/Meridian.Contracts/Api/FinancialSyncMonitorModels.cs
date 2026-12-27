using Meridian.Contracts.Integrations;

namespace Meridian.Contracts.Api;

/// <summary>Operator-safe, authoritative financial status shared by both workstations.</summary>
public sealed record FinancialConnectionSummary(string ItemId, string Institution, string ConnectionId,
    string Environment, IReadOnlyList<Guid> AccountIds, DateTimeOffset? LastSuccessfulAt,
    FinancialSyncRun? LastAttempt, string AccessStatus, bool CanSync, DateTimeOffset? NextDueAt)
{
    public FinancialDeliveryHealth? Delivery { get; init; }
    public IReadOnlyDictionary<Guid, string> AccountNames { get; init; } = new Dictionary<Guid, string>();
}

public sealed record FinancialSyncRunView(FinancialRunDetail Detail, bool CanRetry, bool CanRevalidate,
    bool CanReview, bool CanRefetch, string Guidance, IReadOnlyList<Guid> ExcludableIssueIds)
{
    public FinancialDeliveryFailure? RetryableDelivery { get; init; }
    public bool CanRetryDelivery => RetryableDelivery is not null;
}

public sealed record FinancialRecoveryRequest(string ItemId, long ExpectedVersion, string? RefetchReason = null,
    FinancialDeliveryRetry? Delivery = null);
public sealed record FinancialResolutionRequest(string ItemId, Guid RunId, long ExpectedVersion, FinancialReviewAction Action, string Reason);
