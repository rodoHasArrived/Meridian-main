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
    /// An action both ids hold is returned once. A duplicate's action that matches an earlier or cancelled version
    /// of this security's action is that action too, so the correction or cancellation stands.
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
        // Every version counts. After a correction or cancellation, a duplicate's copy matches only the older one.
        var known = CorporateActionEffectiveStateProjector.Project(own, DateTimeOffset.UtcNow)
            .Where(static state => state.IsCancelled || IsConfirmed(state)).SelectMany(state => Versions(state, securityId)).ToList();
        foreach (var id in merged)
        {
            var stored = await service.GetCorporateActionsAsync(id, ct).ConfigureAwait(false);
            if (stored.FirstOrDefault(action => action.SecurityId != id) is { } foreign)
                throw new InvalidOperationException($"Corporate action {foreign.CorpActId} belongs to another security.");
            var here = new List<(CorporateActionDto Action, string Terms, bool Cancelled)>();
            foreach (var state in CorporateActionEffectiveStateProjector.Project(stored, DateTimeOffset.UtcNow).Where(IsConfirmed))
            {
                var terms = Terms(state.Effective, id);
                if (known.Any(other => other.Terms == terms))
                    continue;
                // Versions of one event that share a day but not the final terms: applying both would count it twice.
                var versions = Versions(state, id).ToArray();
                if (known.Where(other => !other.Cancelled && versions.Any(version => version.Action.ExDate == other.Action.ExDate
                        && CorporateActionEventTypes.Normalize(version.Action.EventType) == CorporateActionEventTypes.Normalize(other.Action.EventType)))
                    .Select(static other => other.Action).FirstOrDefault() is { } differing)
                {
                    throw new InvalidOperationException(
                        $"Securities {securityId} and {id} were merged, but their stored {state.Effective.EventType} terms on {differing.ExDate:yyyy-MM-dd} differ "
                        + $"(corporate actions {differing.CorpActId} and {state.Effective.CorpActId}). Correct or cancel one of them.");
                }

                here.AddRange(versions);
                all.AddRange(state.Timeline.Select(action => action with
                {
                    SecurityId = securityId,
                    NewSecurityId = action.NewSecurityId == id ? securityId : action.NewSecurityId
                }));
            }

            known.AddRange(here);
        }

        return all;

        static bool IsConfirmed(CorporateActionEffectiveState state) =>
            !state.IsCancelled && state.Effective.LifecycleState is null or CorporateActionLifecycleStates.Confirmed;

        IEnumerable<(CorporateActionDto Action, string Terms, bool Cancelled)> Versions(CorporateActionEffectiveState state, Guid storedFor) =>
            state.Timeline.Select(action => (action, Terms(action, storedFor), state.IsCancelled));

        // What a holder receives. Feeds often differ in the record or pay date they state for one event, so those
        // are left out, a split pays nothing in any currency, and a rename may name its own security or leave that out.
        string Terms(CorporateActionDto action, Guid storedFor) => CorporateActionEconomicFingerprint.Compute(action with
        {
            SecurityId = securityId,
            NewSecurityId = action.NewSecurityId == storedFor ? null : action.NewSecurityId,
            Currency = CorporateActionEventTypes.Normalize(action.EventType) is CorporateActionEventTypes.StockSplit or CorporateActionEventTypes.ReverseStockSplit ? null : action.Currency,
            RecordDate = null,
            PayDate = null
        });
    }
}
