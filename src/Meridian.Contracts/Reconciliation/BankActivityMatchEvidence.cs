using System.Text.Json.Serialization;

namespace Meridian.Contracts.Reconciliation;

/// <summary>A rule conclusion on one retained statement line. Never posting authority.</summary>
public sealed record BankMovementClassification(
    Guid LineId, DateOnly BookingDate, DateOnly ValueDate, string Amount, string Category,
    string Rule, string Reason, bool ReviewRequired);

public sealed record BankMovementCategoryCount(string Category, int Movements, int ReviewRequired);

/// <summary>Bank transactions corroborate the statement. Their signed amounts never enter the ledger allocation.</summary>
public sealed record BankActivityAllocation(
    Guid ReceiptId, Guid BatchId, Guid LineId, int Revision, DateOnly BookingDate, string Amount);

public sealed record BankActivityMatchEvidence(
    string Rule, string Status, int CandidateCount, Guid AccountId, string Currency,
    Guid StatementReceiptId, Guid StatementBatchId, int StatementRevision,
    IReadOnlyList<Guid> StatementLineIds, IReadOnlyList<BankActivityAllocation> Feed,
    IReadOnlyList<Guid> LedgerEntryIds, string? StatementTotal, string? FeedTotal, string? Residual,
    string EvidenceDigest)
{
    // Absent on legacy artifacts and rows without an authoritative statement movement.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BankMovementClassification>? Classifications { get; init; }
}

public sealed record BankReconciliationReview(
    Guid ReceiptId, string? Digest, bool Current, int MatchedMovements,
    int CorroboratedMovements, int CashMatches, int UnallocatedFeedMovements,
    string? ReportWorkflowId = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BankMovementCategoryCount>? Categories { get; init; }
}
