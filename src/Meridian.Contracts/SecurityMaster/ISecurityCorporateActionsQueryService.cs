namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// Reads corporate actions without requiring unrelated Security Master queries.
/// </summary>
public interface ISecurityCorporateActionsQueryService
{
    /// <summary>
    /// Returns the time-ordered list of corporate action events for a security.
    /// Returns an empty list when no corporate actions are recorded.
    /// </summary>
    Task<IReadOnlyList<CorporateActionDto>> GetCorporateActionsAsync(Guid securityId, CancellationToken ct = default);

    /// <summary>
    /// Returns the corporate-action revisions for a security with
    /// <see cref="CorporateActionDto.RecordedAtUtc"/> populated where the source can establish
    /// record time. Only record-time cut-off replay asks for this; the ordinary query keeps the
    /// established representation. Sources without record time return the ordinary rows, which
    /// makes cut-off replay fail closed.
    /// </summary>
    Task<IReadOnlyList<CorporateActionDto>> GetCorporateActionRevisionsAsync(Guid securityId, CancellationToken ct = default)
        => GetCorporateActionsAsync(securityId, ct);
}
