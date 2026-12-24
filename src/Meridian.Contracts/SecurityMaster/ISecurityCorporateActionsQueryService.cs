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

    /// <summary>
    /// Every other id under which this security is recorded because duplicates were merged: the survivor, and
    /// whatever was merged into it. A merge moves no history, so stored actions stay under the id they were
    /// recorded for. Empty when nothing was merged, or when the reader does not know merges.
    /// </summary>
    Task<IReadOnlyList<Guid>> FindMergedSecurityIdsAsync(Guid securityId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<Guid>>([]);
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

    /// <summary>
    /// The RAW rows of a security, with the confirmed actions stored under its merged duplicates. Those are
    /// returned under <paramref name="securityId"/> and keep their action id, so a caller sees one security.
    /// An action both ids hold is returned once.
    /// </summary>
    /// <exception cref="InvalidOperationException">The duplicates state different terms for one event, or a row belongs to another security.</exception>
    public static async Task<IReadOnlyList<CorporateActionDto>> GetCorporateActionsIncludingMergedAsync(
        this ISecurityCorporateActionsQueryService service, Guid securityId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(service);
        var own = await service.GetCorporateActionsAsync(securityId, ct).ConfigureAwait(false);
        if (await service.FindMergedSecurityIdsAsync(securityId, ct).ConfigureAwait(false) is not { Count: > 0 } merged)
            return own;

        var all = own.ToList();
        var known = Confirmed(own).Select(static state => state.Effective).ToList();
        foreach (var id in merged)
        {
            var stored = await service.GetCorporateActionsAsync(id, ct).ConfigureAwait(false);
            if (stored.FirstOrDefault(action => action.SecurityId != id) is { } foreign)
                throw new InvalidOperationException($"Corporate action {foreign.CorpActId} belongs to another security.");
            var here = new List<CorporateActionDto>();
            foreach (var state in Confirmed(stored))
            {
                var same = known.Where(other => other.ExDate == state.Effective.ExDate && other.EventType == state.Effective.EventType).ToArray();
                if (same.Any(other => Terms(other, securityId) == Terms(state.Effective, id)))
                    continue;
                if (same.Length > 0)
                {
                    throw new InvalidOperationException(
                        $"Securities {securityId} and {id} were merged, but their stored {state.Effective.EventType} terms on {state.Effective.ExDate:yyyy-MM-dd} differ "
                        + $"(corporate actions {same[0].CorpActId} and {state.Effective.CorpActId}). Correct or cancel one of them.");
                }

                here.Add(state.Effective);
                all.AddRange(state.Timeline.Select(action => action with
                {
                    SecurityId = securityId,
                    NewSecurityId = action.NewSecurityId == id ? securityId : action.NewSecurityId
                }));
            }

            known.AddRange(here);
        }

        return all;

        static IEnumerable<CorporateActionEffectiveState> Confirmed(IReadOnlyList<CorporateActionDto> actions) =>
            CorporateActionEffectiveStateProjector.Project(actions, DateTimeOffset.UtcNow).Where(static state =>
                !state.IsCancelled && state.Effective.LifecycleState is null or CorporateActionLifecycleStates.Confirmed);

        // What a holder receives. Feeds often differ in the record or pay date they state for one event, so those
        // are left out, and a rename may name its own security or leave that out.
        string Terms(CorporateActionDto action, Guid storedFor) => CorporateActionEconomicFingerprint.Compute(action with
        {
            SecurityId = securityId,
            NewSecurityId = action.NewSecurityId == storedFor ? null : action.NewSecurityId,
            RecordDate = null,
            PayDate = null
        });
    }
}
