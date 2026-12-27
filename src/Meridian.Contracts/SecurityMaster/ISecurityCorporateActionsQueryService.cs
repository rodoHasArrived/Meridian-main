namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// Reads corporate actions without requiring unrelated Security Master queries.
/// </summary>
public interface ISecurityCorporateActionsQueryService
{
    /// <summary>
    /// Returns the time-ordered list of corporate action events for a security.
    /// Returns an empty list when no corporate actions are recorded.
    /// <para>These are the RAW append-only rows: an amended or cancelled action appears beside the row
    /// that replaced it. Anything that computes money, quantities or a schedule reads
    /// <see cref="SecurityCorporateActionsQueryExtensions.GetEffectiveCorporateActionsAsync"/> instead.
    /// CorporateActionRawReadRatchetTests lists every raw caller and why it needs the rows.</para>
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

/// <summary>The default corporate-action read.</summary>
public static class SecurityCorporateActionsQueryExtensions
{
    /// <summary>
    /// The actions in force at <paramref name="asOf"/>: each amendment chain once, on its latest terms,
    /// with cancelled actions left out.
    /// </summary>
    public static async Task<IReadOnlyList<CorporateActionDto>> GetEffectiveCorporateActionsAsync(
        this ISecurityCorporateActionsQueryService service, Guid securityId, DateTimeOffset asOf, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(service);
        return CorporateActionEffectiveStateProjector.ProjectEffectiveActions(
            await service.GetCorporateActionsAsync(securityId, ct).ConfigureAwait(false), asOf);
    }
}
