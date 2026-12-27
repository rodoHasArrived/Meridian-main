using Meridian.Contracts.DirectLending;

namespace Meridian.Storage.DirectLending;

/// <summary>
/// Authority for statement history when Direct Lending uses PostgreSQL. The version covers
/// both statement transitions and servicing commits, so absence proofs cannot cross a payment.
/// </summary>
public interface IServicerRemittanceStore
{
    Task<RemittanceSnapshot> LoadRemittanceStateAsync(CancellationToken ct = default);

    /// <summary>
    /// Replaces the snapshot and its complete set of live authorizations, optionally inserting
    /// one immutable transaction-only report. False means reload and re-evaluate the operation.
    /// </summary>
    Task<bool> TrySaveRemittanceStateAsync(
        long expectedVersion,
        string json,
        IReadOnlyList<RemittanceFence> activeClaims,
        RemittanceReport? report,
        CancellationToken ct = default);
}

/// <summary>The application checks every report against its retained or migrated evidence.</summary>
public sealed record RemittanceSnapshot(long Version, string? Json, IReadOnlyList<RemittanceReceipt> Receipts)
{
    public IReadOnlyList<Guid> TransactionReportIds { get; init; } = [];
    public IReadOnlyDictionary<Guid, RemittanceReportEvidence>? TransactionReports { get; init; }
    public bool HasLegacyIntake { get; init; }
}

/// <summary>Evidence retained by the original report, independent of statement state.</summary>
public sealed record RemittanceReportEvidence(string? FileHash, IReadOnlyList<Guid> TransactionLineIds);

/// <summary>One immutable owner, command and loan-event linkage across all target loans.</summary>
public sealed record RemittanceReceipt(
    Guid OwnerId, Guid AttemptId, Guid CommandId, Guid LoanId, Guid EventId, string IntentHash)
{
    public RemittanceFence? Fence { get; init; }
}

/// <summary>Preassigned batch and line identifiers survive a lost commit response.</summary>
public sealed record RemittanceReport(
    ServicerReportBatchDto Batch, IReadOnlyList<ServicerTransactionReportLineDto> Lines);
