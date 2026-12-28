using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;

namespace Meridian.Contracts.Integrations;

/// <summary>Item-level checkpoint partition. Account mapping and credential versions are separate, mutable evidence.</summary>
public sealed record FinancialSyncScope(
    string TenantId, string CompanyId, string ProviderId, string ConnectionId,
    string Environment, string ItemId, string Stream)
{
    [JsonIgnore]
    public string Key
    {
        get
        {
            string[] parts = [TenantId, CompanyId, ProviderId, ConnectionId, Environment, ItemId, Stream];
            if (parts.Any(string.IsNullOrWhiteSpace) ||
                new[] { TenantId, CompanyId }.Any(value => value.Trim().Equals("all", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("A concrete financial synchronization scope is required.");
            return Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(parts));
        }
    }

    /// <summary>Display label derived by the publisher and independently verified at the storage boundary.</summary>
    [JsonIgnore]
    public string SourceName => string.IsNullOrWhiteSpace(ProviderId)
        ? throw new ArgumentException("A financial activity provider is required.")
        : char.ToUpperInvariant(ProviderId[0]) + ProviderId[1..];

    public string SourceKey(string externalAccountId, string transactionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(externalAccountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(transactionId);
        return Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new[] { Key, externalAccountId, transactionId }));
    }
}

[JsonConverter(typeof(JsonStringEnumConverter<FinancialSyncStatus>))]
public enum FinancialSyncStatus
{
    Requested, Fetching, Staged, Validating, NeedsReview, Publishing, Completed, Retryable, Blocked, Cancelled
}

public static class FinancialSyncLifecycle
{
    public static bool Allows(FinancialSyncStatus from, FinancialSyncStatus to) => (from, to) switch
    {
        (FinancialSyncStatus.Requested, FinancialSyncStatus.Fetching) => true,
        (FinancialSyncStatus.Fetching, FinancialSyncStatus.Staged) => true,
        (FinancialSyncStatus.Staged, FinancialSyncStatus.Validating) => true,
        (FinancialSyncStatus.Validating, FinancialSyncStatus.NeedsReview or FinancialSyncStatus.Publishing) => true,
        (FinancialSyncStatus.Publishing, FinancialSyncStatus.Completed) => true,
        (FinancialSyncStatus.NeedsReview, FinancialSyncStatus.Validating or FinancialSyncStatus.Fetching) => true,
        (FinancialSyncStatus.Retryable or FinancialSyncStatus.Cancelled or FinancialSyncStatus.Blocked, FinancialSyncStatus.Fetching) => true,
        (FinancialSyncStatus.Requested or FinancialSyncStatus.Fetching or FinancialSyncStatus.Staged or
            FinancialSyncStatus.Validating or FinancialSyncStatus.Publishing,
            FinancialSyncStatus.Cancelled or FinancialSyncStatus.Retryable or FinancialSyncStatus.Blocked) => true,
        _ => false
    };
}

public sealed record FinancialAccountBinding(string ExternalAccountId, Guid AccountId, Guid EntityId, string Currency);

public sealed record FinancialSyncRequest(
    FinancialSyncScope Scope, Guid CommandId, string Actor, string Fingerprint, string BindingVersion,
    IReadOnlyList<FinancialAccountBinding> Accounts);

/// <summary>Internal continuation, deliberately omitted from serialized operator evidence.</summary>
public sealed record FinancialSyncCheckpoint(long Version, [property: JsonIgnore] string? Cursor)
{
    public override string ToString() => $"Checkpoint version {Version}";
}

public sealed record FinancialSyncAttempt(Guid RunId, int Number, long CheckpointVersion, DateTimeOffset StartedAt,
    string? Outcome, int PageCount, string RequestedBy, string? RefetchReason);

public sealed record FinancialSyncPageEvidence(int Attempt, int Ordinal, string? RequestId, int Received,
    bool HasMore, string Digest);

/// <summary>Safe for both workstations. Fetch completeness, publication and balance verification are independent.</summary>
public sealed record FinancialSyncRun(
    Guid RunId, string ItemId, string ConnectionId, string Environment, string Stream,
    FinancialSyncStatus Status, DateTimeOffset StartedAt, DateTimeOffset UpdatedAt,
    int Attempt, int PageCount, bool RetrievalComplete, Guid? ReceiptId, string? FailureCode,
    FinancialImportCounts Counts, FinancialVerification Verification, long Version)
{
    [JsonIgnore]
    public bool IsReplay { get; init; }
}

public sealed record FinancialSyncResult(Guid RunId, FinancialSyncStatus Status, Guid? ReceiptId,
    FinancialImportCounts Counts, FinancialVerification Verification, string? FailureCode);

public sealed record FinancialRunDetail(
    FinancialSyncRun Run, IReadOnlyList<FinancialSyncAttempt> Attempts, IReadOnlyList<FinancialSyncPageEvidence> Pages,
    IReadOnlyList<FinancialImportIssue> Exceptions, IReadOnlyList<FinancialControlTotal> Controls,
    IReadOnlyList<FinancialReviewDecision> Decisions, IReadOnlyList<FinancialRevisionSummary> Revisions)
{
    /// <summary>Latest assessment of the connection, distinct from the original run controls.</summary>
    public IReadOnlyList<FinancialBalanceAssessment> BalanceAssessments { get; init; } = [];
    public bool BalanceRefreshPending { get; init; }
    public IReadOnlyList<FinancialDeliveryFailure> FailedDeliveries { get; init; } = [];
}
