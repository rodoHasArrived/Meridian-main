using System.Globalization;
using Meridian.Contracts.Workstation;

namespace Meridian.Execution.Services;

/// <summary>
/// Operator remarks appended to the execution audit trail beside what they are about: the reason for an
/// action already taken, and what a broker said about an order whose outcome is unknown. Each is an
/// append. Neither reads as an outcome, and neither reaches an order, a control or the recovery state.
/// </summary>
public static class ExecutionOperatorNotes
{
    public const int MaxTextLength = 1000;
    public const string ActionReasonAction = "ActionReasonRecorded";
    public const string BrokerNoteAction = "BrokerOutcomeNoteRecorded";
    public const string KillSwitchAction = "CircuitBreakerOpened";
    public const string PositionCloseAction = "ClosePosition";

    /// <summary>Outcome recorded on a broker note, so nothing reading outcomes takes it for a settled order.</summary>
    public const string UnresolvedOutcome = "Unresolved";

    private const string NoteSourceKey = "brokerNoteSource";
    private const string NoteObservedAtKey = "brokerNoteObservedAtUtc";
    private const string FundAccountKey = "fundAccountId";
    private static readonly string[] NoteSources = ["Phone", "Portal"];

    /// <summary>The source as recorded, or null when it is not one of the accepted ones.</summary>
    public static string? NormalizeSource(string? source) =>
        NoteSources.FirstOrDefault(known => string.Equals(known, source?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The kill switch or position close <paramref name="actor"/> took under <paramref name="actionId"/>,
    /// or null. Another person's action is not found: only who acted can say why.
    /// </summary>
    public static async Task<ExecutionAuditEntry?> FindOwnActionAsync(
        ExecutionAuditTrailService audit, string actionId, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(audit);
        return (await audit.GetAllAsync(ct).ConfigureAwait(false)).LastOrDefault(entry =>
            entry.Action is KillSwitchAction or PositionCloseAction
            && string.Equals(entry.CorrelationId, actionId, StringComparison.Ordinal)
            && string.Equals(entry.Actor, actor, StringComparison.Ordinal));
    }

    public static async Task<OperatorActionReasonDto> RecordActionReasonAsync(
        ExecutionAuditTrailService audit, ExecutionAuditEntry action, string actionId, string reason, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(action);
        var entry = await audit.RecordAsync(
            category: "OperatorAction",
            action: ActionReasonAction,
            outcome: "Recorded",
            actor: actor,
            brokerName: action.BrokerName,
            orderId: action.OrderId,
            symbol: action.Symbol,
            correlationId: actionId,
            message: "Reason given after the action.",
            reason: reason,
            metadata: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["linkedAuditId"] = action.AuditId,
                ["linkedAction"] = action.Action
            },
            ct: ct).ConfigureAwait(false);
        return new(entry.AuditId, actionId, action.AuditId, action.Action, reason, actor, entry.OccurredAt);
    }

    public static async Task<BrokerOutcomeNoteDto> RecordBrokerNoteAsync(
        ExecutionAuditTrailService audit, Guid accountId, string orderId, string? symbol, string? brokerName,
        string source, DateTimeOffset observedAt, string text, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(audit);
        var entry = await audit.RecordAsync(
            category: "OperatorAction",
            action: BrokerNoteAction,
            outcome: UnresolvedOutcome,
            actor: actor,
            brokerName: brokerName,
            orderId: orderId,
            symbol: symbol,
            message: text,
            metadata: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [NoteSourceKey] = source,
                [NoteObservedAtKey] = observedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                [FundAccountKey] = accountId.ToString("D")
            },
            ct: ct).ConfigureAwait(false);
        return new(entry.AuditId, orderId, source, observedAt.ToUniversalTime(), text, actor, entry.OccurredAt);
    }

    /// <summary>The notes kept for one account, newest first. The caller authorizes the account.</summary>
    public static async Task<BrokerOutcomeNotesDto> ReadBrokerNotesAsync(
        ExecutionAuditTrailService audit, Guid accountId, int limit, DateTimeOffset asOf, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(audit);
        var notes = (await audit.GetAllAsync(ct).ConfigureAwait(false))
            .Where(static entry => entry is { Action: BrokerNoteAction, OrderId: not null, Metadata: not null })
            .Where(entry => string.Equals(Read(entry, FundAccountKey), accountId.ToString("D"), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(static entry => entry.OccurredAt)
            .Take(limit + 1)
            .Select(static entry => new BrokerOutcomeNoteDto(entry.AuditId, entry.OrderId!, Read(entry, NoteSourceKey) ?? "Unknown",
                DateTimeOffset.TryParse(Read(entry, NoteObservedAtKey), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var observed)
                    ? observed : entry.OccurredAt,
                entry.Message ?? string.Empty, entry.Actor ?? "Unknown", entry.OccurredAt))
            .ToArray();
        return new(accountId, asOf, notes.Length > limit, notes.Take(limit).ToArray());
    }

    private static string? Read(ExecutionAuditEntry entry, string key) =>
        entry.Metadata?.FirstOrDefault(pair => string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)).Value;
}
