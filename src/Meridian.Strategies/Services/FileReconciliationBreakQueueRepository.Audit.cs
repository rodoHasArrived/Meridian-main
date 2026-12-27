using System.Text.Json;
using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Services;

public partial class ReconciliationBreakQueueRepository
{
    private ReconciliationBreakQueueAuditEvent CreateAudit(ReconciliationCaseworkCommand command, ReconciliationBreakQueueItem before, ReconciliationBreakQueueItem after, DateTimeOffset now)
        => new(
            EventId: Guid.NewGuid().ToString("N"),
            BreakId: command.BreakId,
            EventType: ToAuditEventType(command.Action),
            PreviousStatus: before.Status,
            NewStatus: after.Status,
            PreviousLifecycleState: before.LifecycleState,
            NewLifecycleState: after.LifecycleState,
            OccurredAt: now,
            AssignedTo: after.AssignedTo,
            ReviewedBy: after.ReviewedBy,
            ResolvedBy: after.ResolvedBy,
            Note: command.Note,
            ExceptionRoute: after.ExceptionRoute,
            ToleranceBand: after.ToleranceBand,
            RequiredSignoffRole: after.RequiredSignoffRole,
            SignoffStatus: after.SignoffStatus,
            ExternalAccountId: after.ExternalAccountId,
            CustodianId: after.CustodianId,
            UpstreamSyncCursor: after.UpstreamSyncCursor,
            Actor: command.Actor,
            BeforePayload: JsonSerializer.Serialize(before, _jsonOptions),
            AfterPayload: JsonSerializer.Serialize(after, _jsonOptions),
            CorrelationId: command.CorrelationId,
            CommandId: command.CommandId,
            Source: command.Source,
            Reason: command.Reason,
            CausationId: command.CausationId);

    private static string ToAuditEventType(ReconciliationCaseworkAction action)
        => action switch
        {
            ReconciliationCaseworkAction.Assign => "Assigned",
            ReconciliationCaseworkAction.ChangePriority => "PriorityChanged",
            ReconciliationCaseworkAction.TransitionStatus => "StatusChanged",
            ReconciliationCaseworkAction.AddComment => "CommentAdded",
            ReconciliationCaseworkAction.EditComment => "CommentEdited",
            ReconciliationCaseworkAction.DeleteComment => "CommentDeleted",
            ReconciliationCaseworkAction.SetRootCause => "RootCauseSet",
            ReconciliationCaseworkAction.SetResolution => "ResolutionSet",
            ReconciliationCaseworkAction.LinkEvidence => "EvidenceLinked",
            ReconciliationCaseworkAction.SignOff => "SignedOff",
            ReconciliationCaseworkAction.Reopen => "Reopen",
            ReconciliationCaseworkAction.Resolve => "ResolutionSet",
            ReconciliationCaseworkAction.Waive => "Waived",
            ReconciliationCaseworkAction.Supersede => "Superseded",
            _ => action.ToString()
        };

    public async Task<IReadOnlyList<ReconciliationBreakQueueAuditEvent>> GetAuditHistoryAsync(string breakId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(breakId);
        ReconciliationBreakQueueAuditEvent[] all;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            all = _auditEvents.ToArray();
        }
        finally
        {
            _gate.Release();
        }

        return BuildAuditHistory(all, breakId);
    }

    public async Task<IReadOnlyList<ReconciliationBreakQueueAuditEvent>> GetAuditHistoryAsync(
        ReconciliationBreakQueueScope scope,
        string breakId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(breakId);
        ReconciliationBreakQueueAuditEvent[] scoped;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            scoped = _auditEvents
                .Where(entry =>
                    string.Equals(entry.TenantId, scope.TenantId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(entry.CompanyId, scope.CompanyId, StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }

        return BuildAuditHistory(scoped, breakId);
    }

    private static IReadOnlyList<ReconciliationBreakQueueAuditEvent> BuildAuditHistory(
        IReadOnlyList<ReconciliationBreakQueueAuditEvent> all,
        string breakId)
    {
        // Follow "BreakIdMigrated" links so a re-keyed case surfaces its full pre-migration trail,
        // which remains stored immutably under the superseded break id (the migration event carries
        // the prior item — and thus the prior break id — in its BeforePayload).
        var relevantIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { breakId };
        var pending = new Queue<string>();
        pending.Enqueue(breakId);
        while (pending.Count > 0)
        {
            var currentId = pending.Dequeue();
            foreach (var migration in all.Where(entry =>
                entry.EventType == "BreakIdMigrated"
                && string.Equals(entry.BreakId, currentId, StringComparison.OrdinalIgnoreCase)))
            {
                var previousId = TryReadBreakIdFromPayload(migration.BeforePayload);
                if (previousId is not null && relevantIds.Add(previousId))
                {
                    pending.Enqueue(previousId);
                }
            }
        }

        return all
            .Where(entry => relevantIds.Contains(entry.BreakId))
            .OrderBy(static entry => entry.Sequence)
            .ThenBy(static entry => entry.OccurredAt)
            .ToArray();
    }

    private static string? TryReadBreakIdFromPayload(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.TryGetProperty("breakId", out var value)
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<ReconciliationBreakQueueItem?> RebuildSnapshotFromAuditAsync(string breakId, CancellationToken ct = default)
    {
        var history = await GetAuditHistoryAsync(breakId, ct).ConfigureAwait(false);
        ReconciliationBreakQueueItem? rebuilt = null;
        foreach (var auditEvent in history.OrderBy(static entry => entry.Sequence).ThenBy(static entry => entry.OccurredAt))
        {
            if (string.Equals(auditEvent.EventType, "CaseDeleted", StringComparison.Ordinal))
            {
                rebuilt = null;
                continue;
            }
            if (string.IsNullOrWhiteSpace(auditEvent.AfterPayload))
            {
                continue;
            }

            rebuilt = JsonSerializer.Deserialize<ReconciliationBreakQueueItem>(auditEvent.AfterPayload, _jsonOptions)
                ?? throw new InvalidDataException(
                    $"Reconciliation audit event '{auditEvent.EventId}' retained a null case snapshot.");
        }

        return rebuilt;
    }

    public async Task<ReconciliationBreakQueueItem?> RebuildSnapshotFromAuditAsync(
        ReconciliationBreakQueueScope scope,
        string breakId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var history = await GetAuditHistoryAsync(scope, breakId, ct).ConfigureAwait(false);
        ReconciliationBreakQueueItem? rebuilt = null;
        foreach (var auditEvent in history.OrderBy(static entry => entry.Sequence).ThenBy(static entry => entry.OccurredAt))
        {
            if (string.Equals(auditEvent.EventType, "CaseDeleted", StringComparison.Ordinal))
            {
                rebuilt = null;
                continue;
            }

            if (string.IsNullOrWhiteSpace(auditEvent.AfterPayload))
            {
                continue;
            }

            var candidate = JsonSerializer.Deserialize<ReconciliationBreakQueueItem>(auditEvent.AfterPayload, _jsonOptions)
                ?? throw new InvalidDataException(
                    $"Reconciliation audit event '{auditEvent.EventId}' retained a null case snapshot.");
            if (!scope.Owns(candidate))
            {
                return null;
            }

            rebuilt = candidate;
        }

        return rebuilt;
    }
}
