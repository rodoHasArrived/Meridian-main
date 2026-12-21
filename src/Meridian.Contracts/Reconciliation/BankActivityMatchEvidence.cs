namespace Meridian.Contracts.Reconciliation;

/// <summary>Bank transactions corroborate the statement. Their signed amounts never enter the ledger allocation.</summary>
public sealed record BankActivityAllocation(
    Guid ReceiptId, Guid BatchId, Guid LineId, int Revision, DateOnly BookingDate, string Amount);

public sealed record BankActivityMatchEvidence(
    string Rule, string Status, int CandidateCount, Guid AccountId, string Currency,
    Guid StatementReceiptId, Guid StatementBatchId, int StatementRevision,
    IReadOnlyList<Guid> StatementLineIds, IReadOnlyList<BankActivityAllocation> Feed,
    IReadOnlyList<Guid> LedgerEntryIds, string? StatementTotal, string? FeedTotal, string? Residual,
    string EvidenceDigest);

public sealed record BankReconciliationReview(
    Guid ReceiptId, string? Digest, bool Current, int MatchedMovements,
    int CorroboratedMovements, int CashMatches, int UnallocatedFeedMovements,
    string? ReportWorkflowId = null);
