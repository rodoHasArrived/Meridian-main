namespace Meridian.DataIntegration.Reconciliation;

/// <summary>
/// What the Security Master answered for one identifier on one date when a statement run was compared.
/// Retained with the match artifact so a replay uses the same answer after the Security Master changes.
/// </summary>
/// <param name="Identifier">The identifier as compared: trimmed and upper-cased.</param>
/// <param name="AsOf">Statement, trade or book date the identifier was resolved at.</param>
/// <param name="Status">One of <see cref="StatementSecurityResolutionStatuses"/>.</param>
/// <param name="IdentifierKind">The kind that answered; null when nothing did.</param>
/// <param name="SecurityId">Set only when exactly one security claimed the identifier.</param>
/// <param name="CandidateSecurityIds">Every claimant when the identifier is ambiguous; otherwise empty.</param>
public sealed record StatementSecurityResolution(
    string Identifier,
    DateOnly AsOf,
    string Status,
    string? IdentifierKind,
    Guid? SecurityId,
    IReadOnlyList<Guid> CandidateSecurityIds);

/// <summary>Outcomes recorded on <see cref="StatementSecurityResolution.Status"/>.</summary>
public static class StatementSecurityResolutionStatuses
{
    public const string Resolved = "Resolved";
    public const string Ambiguous = "Ambiguous";
    public const string NotFound = "NotFound";

    /// <summary>The Security Master could not be read, so the identifier was compared as text.</summary>
    public const string Unavailable = "Unavailable";
}
