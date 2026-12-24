using System.Text.Json;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.DirectLending;

namespace Meridian.Storage.DirectLending;

public sealed record DirectLendingOutboxMessage(
    Guid OutboxMessageId,
    string Topic,
    string MessageKey,
    string PayloadJson,
    string? HeadersJson,
    DateTimeOffset OccurredAt,
    DateTimeOffset VisibleAfter,
    DateTimeOffset? ProcessedAt,
    int ErrorCount,
    string? LastError)
{
    internal const string TenantHeader = "tenantId";

    /// <summary>The tenant that committed this work, or null for a message committed without one.</summary>
    public string? RetainedTenantId
    {
        get
        {
            if (string.IsNullOrWhiteSpace(HeadersJson))
                return null;
            using var headers = JsonDocument.Parse(HeadersJson);
            return headers.RootElement.ValueKind == JsonValueKind.Object
                && headers.RootElement.TryGetProperty(TenantHeader, out var tenant)
                && tenant.ValueKind == JsonValueKind.String
                && TenantReadPredicate.IsResolvedTenant(tenant.GetString())
                    ? tenant.GetString()
                    : null;
        }
    }
}

public sealed record OperationsWorkflowAuditRecord(
    Guid AuditId,
    DateTimeOffset OccurredAtUtc,
    string WorkflowId,
    Guid FundAccountId,
    string PeriodId,
    string EventType,
    string? FromState,
    string? ToState,
    string? Gate,
    string? FromGateStatus,
    string? ToGateStatus,
    string Actor,
    string Rationale,
    string? TraceId,
    string? RequestId,
    string? SessionId,
    string? RunId,
    string? BrokerReferenceId,
    string? SecurityReferenceId,
    string? LedgerReferenceId,
    string? ReconciliationReferenceId,
    string? EvidenceReferenceId,
    string? AuditReferenceId,
    string Hash,
    string? PreviousHash,
    string Severity,
    IReadOnlyList<string> Tags);

public sealed record OperationsWorkflowAuditAppendRequest(
    Guid AuditId,
    DateTimeOffset OccurredAtUtc,
    string WorkflowId,
    Guid FundAccountId,
    string PeriodId,
    string EventType,
    string? FromState,
    string? ToState,
    string? Gate,
    string? FromGateStatus,
    string? ToGateStatus,
    string Actor,
    string Rationale,
    string? TraceId,
    string? RequestId,
    string? SessionId,
    string? RunId,
    string? BrokerReferenceId,
    string? SecurityReferenceId,
    string? LedgerReferenceId,
    string? ReconciliationReferenceId,
    string? EvidenceReferenceId,
    string? AuditReferenceId,
    string Severity,
    IReadOnlyList<string> Tags);

/// <summary>
/// Persists direct lending operational cash transactions, allocations, fees, and projection runs.
/// </summary>
public interface IDirectLendingOperationsStore
{
    Task<IReadOnlyList<CashTransactionDto>> GetCashTransactionsAsync(Guid loanId, CancellationToken ct = default);

    Task<IReadOnlyList<PaymentAllocationDto>> GetPaymentAllocationsAsync(Guid loanId, CancellationToken ct = default);

    Task<IReadOnlyList<FeeBalanceDto>> GetFeeBalancesAsync(Guid loanId, CancellationToken ct = default);

    Task<ProjectionRunDto> SaveProjectionRunAsync(ProjectionRunDto run, IReadOnlyList<ProjectedCashFlowDto> flows, CancellationToken ct = default);

    Task<IReadOnlyList<ProjectionRunDto>> GetProjectionRunsAsync(Guid loanId, CancellationToken ct = default);

    Task<IReadOnlyList<ProjectedCashFlowDto>> GetProjectedCashFlowsAsync(Guid projectionRunId, CancellationToken ct = default);

    /// <summary>
    /// Creates a journal or replaces one that is not posted yet. A posted journal is never changed:
    /// the call returns the retained one instead of <paramref name="entry"/>.
    /// </summary>
    Task<JournalEntryDto> SaveJournalEntryAsync(JournalEntryDto entry, CancellationToken ct = default);

    Task<IReadOnlyList<JournalEntryDto>> GetJournalEntriesAsync(Guid loanId, CancellationToken ct = default);

    Task<JournalEntryDto?> GetJournalEntryAsync(Guid journalEntryId, CancellationToken ct = default);

    Task<JournalEntryDto?> MarkJournalPostedAsync(Guid journalEntryId, DateTimeOffset postedAt, CancellationToken ct = default);

    Task<ReconciliationRunDto> SaveReconciliationRunAsync(
        ReconciliationRunDto run,
        IReadOnlyList<ReconciliationResultDto> results,
        IReadOnlyList<ReconciliationExceptionDto> exceptions,
        CancellationToken ct = default);

    Task<IReadOnlyList<ReconciliationRunDto>> GetReconciliationRunsAsync(Guid loanId, CancellationToken ct = default);

    Task<IReadOnlyList<ReconciliationResultDto>> GetReconciliationResultsAsync(Guid reconciliationRunId, CancellationToken ct = default);

    Task<IReadOnlyList<ReconciliationExceptionDto>> GetReconciliationExceptionsAsync(CancellationToken ct = default);

    // Batch forms of the reads above, by loan or run id. Every requested id has an entry, in the
    // same row order as the single read; an id without rows has an empty list.
    Task<IReadOnlyDictionary<Guid, IReadOnlyList<CashTransactionDto>>> GetCashTransactionsByLoanAsync(IReadOnlyCollection<Guid> loanIds, CancellationToken ct = default);

    Task<IReadOnlyDictionary<Guid, IReadOnlyList<PaymentAllocationDto>>> GetPaymentAllocationsByLoanAsync(IReadOnlyCollection<Guid> loanIds, CancellationToken ct = default);

    Task<IReadOnlyDictionary<Guid, IReadOnlyList<ProjectionRunDto>>> GetProjectionRunsByLoanAsync(IReadOnlyCollection<Guid> loanIds, CancellationToken ct = default);

    Task<IReadOnlyDictionary<Guid, IReadOnlyList<ProjectedCashFlowDto>>> GetProjectedCashFlowsByRunAsync(IReadOnlyCollection<Guid> projectionRunIds, CancellationToken ct = default);

    Task<IReadOnlyDictionary<Guid, IReadOnlyList<JournalEntryDto>>> GetJournalEntriesByLoanAsync(IReadOnlyCollection<Guid> loanIds, CancellationToken ct = default);

    Task<IReadOnlyDictionary<Guid, IReadOnlyList<ReconciliationRunDto>>> GetReconciliationRunsByLoanAsync(IReadOnlyCollection<Guid> loanIds, CancellationToken ct = default);

    Task<IReadOnlyDictionary<Guid, IReadOnlyList<ReconciliationResultDto>>> GetReconciliationResultsByRunAsync(IReadOnlyCollection<Guid> reconciliationRunIds, CancellationToken ct = default);

    Task<ReconciliationExceptionDto?> ResolveReconciliationExceptionAsync(Guid exceptionId, string resolutionNote, string? assignedTo, CancellationToken ct = default);

    Task<ServicerReportBatchDto> SaveServicerBatchAsync(
        ServicerReportBatchDto batch,
        IReadOnlyList<ServicerPositionReportLineDto> positionLines,
        IReadOnlyList<ServicerTransactionReportLineDto> transactionLines,
        CancellationToken ct = default);

    Task<ServicerReportBatchDto?> GetServicerBatchAsync(Guid batchId, CancellationToken ct = default);

    Task<IReadOnlyList<ServicerPositionReportLineDto>> GetServicerPositionLinesAsync(Guid batchId, CancellationToken ct = default);

    Task<IReadOnlyList<ServicerTransactionReportLineDto>> GetServicerTransactionLinesAsync(Guid batchId, CancellationToken ct = default);

    Task<IReadOnlyList<DirectLendingOutboxMessage>> GetPendingOutboxMessagesAsync(int take, CancellationToken ct = default);

    /// <summary>Claims only messages that retain the tenant that committed them; the rest stay untouched.</summary>
    Task<IReadOnlyList<DirectLendingOutboxMessage>> GetPendingTenantOutboxMessagesAsync(int take, CancellationToken ct = default);

    /// <summary>Unprocessed messages that a strict tenant host will not deliver.</summary>
    Task<long> CountPendingOutboxMessagesWithoutTenantAsync(CancellationToken ct = default);

    Task MarkOutboxProcessedAsync(Guid outboxMessageId, CancellationToken ct = default);

    Task MarkOutboxFailedAsync(Guid outboxMessageId, string error, CancellationToken ct = default);

    Task<IReadOnlyList<Guid>> GetLoanIdsAsync(CancellationToken ct = default);

    Task<long> GetLatestEventPositionAsync(CancellationToken ct = default);

    Task<IReadOnlyList<Guid>> GetLoanIdsSinceEventPositionAsync(long lastProcessedPosition, CancellationToken ct = default);

    Task<IReadOnlyList<RebuildCheckpointDto>> GetCheckpointsAsync(CancellationToken ct = default);

    Task UpsertCheckpointAsync(RebuildCheckpointDto checkpoint, CancellationToken ct = default);

    Task<OperationsWorkflowAuditRecord> AppendOperationsWorkflowAuditAsync(OperationsWorkflowAuditAppendRequest request, CancellationToken ct = default);

    Task<IReadOnlyList<OperationsWorkflowAuditRecord>> GetOperationsWorkflowAuditAsync(string workflowId, CancellationToken ct = default);
}
