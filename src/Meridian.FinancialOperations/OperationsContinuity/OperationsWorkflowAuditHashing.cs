using System.Text;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;

namespace Meridian.FinancialOperations.OperationsContinuity;

/// <summary>
/// Creates audit hashes and validates operations workflow timelines and hash chains.
/// </summary>
public static class OperationsWorkflowAuditHashing
{
    public static OperationsWorkflowAuditDto Create(
        OperationsWorkflowAuditDraft draft,
        string? previousHash,
        DateTimeOffset occurredAtUtc)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (occurredAtUtc.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("Audit timestamps must be UTC.", nameof(occurredAtUtc));
        }

        if (draft.Outcome is not null)
        {
            VerifiedOperationOutcomeValidator.ValidateAndThrow(draft.Outcome);
        }

        var auditId = Guid.NewGuid();
        var currentHash = ComputeCurrentHash(
            auditId,
            occurredAtUtc,
            draft.WorkflowId,
            draft.FundAccountId,
            draft.PeriodId,
            draft.EventType,
            draft.FromState,
            draft.ToState,
            draft.Gate,
            draft.FromGateStatus,
            draft.ToGateStatus,
            draft.Actor,
            draft.Rationale,
            draft.CorrelationId,
            draft.CorrelationKeys,
            draft.References,
            draft.Outcome,
            previousHash,
            draft.CloseChecklistSnapshot);

        return new OperationsWorkflowAuditDto(
            auditId,
            occurredAtUtc,
            draft.WorkflowId,
            draft.FundAccountId,
            draft.PeriodId,
            draft.EventType,
            draft.FromState,
            draft.ToState,
            draft.Gate,
            draft.FromGateStatus,
            draft.ToGateStatus,
            draft.Actor,
            draft.Rationale,
            draft.CorrelationId,
            draft.CorrelationKeys,
            draft.References,
            previousHash,
            currentHash,
            draft.Outcome)
        { CloseChecklistSnapshot = draft.CloseChecklistSnapshot };
    }

    /// <summary>
    /// Creates the event that follows one with this hash and time. A clock that was set back must not
    /// date an event before the one it follows.
    /// </summary>
    internal static OperationsWorkflowAuditDto CreateNext(
        OperationsWorkflowAuditDraft draft, string? previousHash, DateTimeOffset? previousOccurredAtUtc, DateTimeOffset nowUtc) =>
        Create(draft, previousHash, previousOccurredAtUtc is { } previous && previous > nowUtc ? previous.ToUniversalTime() : nowUtc);

    internal static OperationsWorkflowAuditDto CreateNext(
        OperationsWorkflowAuditDraft draft, OperationsWorkflowAuditDto? previous, DateTimeOffset nowUtc) =>
        CreateNext(draft, previous?.CurrentHash, previous?.OccurredAtUtc, nowUtc);

    /// <summary>
    /// Puts events in the order they were written by following each event's link to the one before it.
    /// Clock time is not that order: a clock set back dates a later event earlier. Events that do not
    /// form one unbroken chain are returned by time, and validation then names the fault.
    /// </summary>
    internal static IReadOnlyList<OperationsWorkflowAuditDto> InChainOrder(IEnumerable<OperationsWorkflowAuditDto> events)
    {
        var byTime = events.OrderBy(static entry => entry.OccurredAtUtc).ThenBy(static entry => entry.AuditId).ToArray();
        var next = new Dictionary<string, OperationsWorkflowAuditDto>(byTime.Length, StringComparer.Ordinal);
        foreach (var entry in byTime)
        {
            // Two events that follow the same one, or two first events, are a forked chain.
            if (!next.TryAdd(entry.PreviousHash ?? string.Empty, entry))
                return byTime;
        }

        var ordered = new List<OperationsWorkflowAuditDto>(byTime.Length);
        for (var key = string.Empty; next.Remove(key, out var entry); key = entry.CurrentHash)
            ordered.Add(entry);
        return ordered.Count == byTime.Length ? ordered : byTime;
    }

    public static bool TryValidateTimeline(
        IReadOnlyList<OperationsTimelineEntryDto> timeline,
        out string blockerCode,
        out string message) =>
        TryValidateChain(timeline.Select(static entry => new OperationsWorkflowAuditDto(
            entry.AuditId,
            entry.OccurredAtUtc,
            entry.WorkflowId,
            entry.FundAccountId,
            entry.PeriodId,
            entry.EventType,
            entry.FromState,
            entry.ToState,
            entry.Gate,
            entry.FromGateStatus,
            entry.ToGateStatus,
            entry.Actor,
            entry.Rationale,
            entry.CorrelationId,
            entry.CorrelationKeys,
            entry.References,
            entry.PreviousHash,
            entry.CurrentHash,
            entry.Outcome)
        { CloseChecklistSnapshot = entry.CloseChecklistSnapshot }).ToArray(), out blockerCode, out message);

    public static bool TryValidateChain(
        IReadOnlyList<OperationsWorkflowAuditDto> timeline,
        out string blockerCode,
        out string message)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        if (timeline.Count == 0)
        {
            blockerCode = "AUDIT_CHAIN_MISSING";
            message = "Workflow close requires at least one append-only audit event.";
            return false;
        }

        string? previousHash = null;
        for (var index = 0; index < timeline.Count; index++)
        {
            var entry = timeline[index];
            if (entry.OccurredAtUtc.Offset != TimeSpan.Zero)
            {
                blockerCode = "AUDIT_CHAIN_INVALID";
                message = $"Audit event {entry.AuditId} timestamp is not UTC.";
                return false;
            }

            // Times may step back where a clock was corrected. Each event's hash covers its time and its
            // link, so the links alone prove the order.
            if (!string.Equals(entry.PreviousHash, previousHash, StringComparison.Ordinal))
            {
                blockerCode = "AUDIT_CHAIN_INVALID";
                message = index == 0
                    ? "First audit event must not reference a previous hash."
                    : $"Audit event {entry.AuditId} does not link to the previous event hash.";
                return false;
            }

            if (entry.CloseChecklistSnapshot is { } snapshot)
            {
                try
                { OperationsWorkflowChecklistSnapshots.Validate(snapshot); }
                catch (InvalidDataException)
                {
                    blockerCode = "AUDIT_CHAIN_INVALID";
                    message = $"Audit event {entry.AuditId} contains an invalid checklist snapshot.";
                    return false;
                }
            }
            var expectedHash = ComputeCurrentHash(
                entry.AuditId,
                entry.OccurredAtUtc,
                entry.WorkflowId,
                entry.FundAccountId,
                entry.PeriodId,
                entry.EventType,
                entry.FromState,
                entry.ToState,
                entry.Gate,
                entry.FromGateStatus,
                entry.ToGateStatus,
                entry.Actor,
                entry.Rationale,
                entry.CorrelationId,
                entry.CorrelationKeys,
                entry.References,
                entry.Outcome,
                entry.PreviousHash,
                entry.CloseChecklistSnapshot);

            if (!string.Equals(entry.CurrentHash, expectedHash, StringComparison.Ordinal))
            {
                blockerCode = "AUDIT_CHAIN_INVALID";
                message = $"Audit event {entry.AuditId} hash does not match its canonical content.";
                return false;
            }

            previousHash = entry.CurrentHash;
        }

        blockerCode = string.Empty;
        message = string.Empty;
        return true;
    }

    private static string ComputeCurrentHash(
        Guid auditId, DateTimeOffset occurredAtUtc, Guid workflowId, Guid fundAccountId, string periodId,
        string eventType, OperationsWorkflowStatusDto fromState, OperationsWorkflowStatusDto toState,
        OperationsGateKeyDto? gate, OperationsGateStatusDto? fromGateStatus, OperationsGateStatusDto? toGateStatus,
        string actor, string? rationale, string? correlationId, OperationsContinuityCorrelationKeysDto? correlationKeys,
        IReadOnlyList<OperationsEvidenceLinkDto> references, VerifiedOperationOutcome? outcome, string? previousHash,
        OperationsCloseChecklistSnapshotDto? checklistSnapshot)
    {
        // Null snapshots keep the original canonical bytes and hashes, including historic chains.
        var contentHash = ComputeBaseHash(auditId, occurredAtUtc, workflowId, fundAccountId, periodId, eventType,
            fromState, toState, gate, fromGateStatus, toGateStatus, actor, rationale, correlationId,
            correlationKeys, references, outcome, previousHash);
        if (checklistSnapshot is null)
            return contentHash;
        OperationsWorkflowChecklistSnapshots.Validate(checklistSnapshot);
        return Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(
            new OperationsWorkflowAuditChecklistHashInput(1, contentHash, checklistSnapshot),
            OperationsWorkflowAuditHashJsonContext.Default.ChecklistAuditHashInput));
    }

    private static string ComputeBaseHash(
        Guid auditId,
        DateTimeOffset occurredAtUtc,
        Guid workflowId,
        Guid fundAccountId,
        string periodId,
        string eventType,
        OperationsWorkflowStatusDto fromState,
        OperationsWorkflowStatusDto toState,
        OperationsGateKeyDto? gate,
        OperationsGateStatusDto? fromGateStatus,
        OperationsGateStatusDto? toGateStatus,
        string actor,
        string? rationale,
        string? correlationId,
        OperationsContinuityCorrelationKeysDto? correlationKeys,
        IReadOnlyList<OperationsEvidenceLinkDto> references,
        VerifiedOperationOutcome? outcome,
        string? previousHash)
    {
        if (outcome is null)
        {
            var legacyHashInput = new OperationsWorkflowAuditLegacyHashInput(
                auditId,
                occurredAtUtc,
                workflowId,
                fundAccountId,
                periodId,
                eventType,
                fromState,
                toState,
                gate,
                fromGateStatus,
                toGateStatus,
                actor,
                rationale,
                correlationId,
                correlationKeys,
                references,
                previousHash);
            var legacyCanonicalJson = JsonSerializer.Serialize(
                legacyHashInput,
                OperationsWorkflowAuditHashJsonContext.Default.LegacyAuditHashInput);
            return Sha256Digest.ComputeUtf8(legacyCanonicalJson);
        }

        VerifiedOperationOutcomeValidator.ValidateAndThrow(outcome);
        var hashInput = new OperationsWorkflowAuditOutcomeHashInput(
            auditId,
            occurredAtUtc,
            workflowId,
            fundAccountId,
            periodId,
            eventType,
            fromState,
            toState,
            gate,
            fromGateStatus,
            toGateStatus,
            actor,
            rationale,
            correlationId,
            correlationKeys,
            references,
            outcome,
            previousHash);
        var canonicalJson = JsonSerializer.Serialize(
            hashInput,
            OperationsWorkflowAuditHashJsonContext.Default.OutcomeAuditHashInput);
        return Sha256Digest.ComputeUtf8(canonicalJson);
    }
}
