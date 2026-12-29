namespace Meridian.Contracts.Workstation;

/// <summary>Why the operator took an action they have already taken.</summary>
/// <param name="ActionId">The action's identity, as its receipt states it.</param>
/// <param name="Reason">The reason, in the operator's words.</param>
public sealed record OperatorActionReasonRequest(string? ActionId, string? Reason);

/// <summary>A recorded reason and the audit entry of the action it explains.</summary>
public sealed record OperatorActionReasonDto(
    string AuditId, string ActionId, string ActionAuditId, string Action, string Reason, string Actor, DateTimeOffset RecordedAt);

/// <summary>What the broker told the operator about an order whose outcome is unknown.</summary>
/// <param name="Source"><c>Phone</c> or <c>Portal</c>.</param>
/// <param name="ObservedAt">When the broker said it or the portal showed it.</param>
/// <param name="Text">What it said.</param>
public sealed record BrokerOutcomeNoteRequest(
    Guid AccountId, string? OrderId, string? Source, DateTimeOffset? ObservedAt, string? Text);

/// <summary>
/// A recorded broker note. It is the operator's account of what they were told, not broker evidence:
/// the order stays unresolved and the live block stays in place.
/// </summary>
public sealed record BrokerOutcomeNoteDto(
    string AuditId, string OrderId, string Source, DateTimeOffset ObservedAt, string Text, string Actor, DateTimeOffset RecordedAt);

/// <summary>The broker notes kept for one account, newest first.</summary>
/// <param name="HasMore">Whether older notes were left out.</param>
public sealed record BrokerOutcomeNotesDto(
    Guid AccountId, DateTimeOffset AsOf, bool HasMore, IReadOnlyList<BrokerOutcomeNoteDto> Notes);
