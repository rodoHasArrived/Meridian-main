using Meridian.Contracts.FundStructure;

namespace Meridian.FinancialOperations.Intercompany;

/// <summary>
/// Resolves each approved arrangement revision once per economic date for a single financial read, instead of
/// once per journal line. Create one for each schedule or calculation and discard it afterwards, so a later read
/// always observes current authority. A refused or failed resolution is not retained; the next line asks again.
/// </summary>
internal sealed class ApprovedArrangementReads(IntercompanyAccountingArrangementService arrangements)
{
    private readonly Dictionary<(string Tenant, Guid Arrangement, Guid Revision, DateOnly? EconomicDate),
        ResolvedIntercompanyAccountingArrangementDto> _resolved = [];

    /// <summary>The revision when it is in effect at the end of <paramref name="economicDate"/>; otherwise refused.</summary>
    public async Task<ResolvedIntercompanyAccountingArrangementDto> ResolveAsync(string tenant, Guid arrangement,
        Guid revision, DateOnly economicDate, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = (tenant, arrangement, revision, (DateOnly?)economicDate);
        if (!_resolved.TryGetValue(key, out var resolved))
            _resolved[key] = resolved = await arrangements.ResolveApprovedRevisionAsync(tenant, arrangement, revision,
                new DateTimeOffset(economicDate.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero), ct).ConfigureAwait(false);
        return resolved;
    }

    /// <summary>The exact approved revision for a proven source inverse, regardless of its effective window.</summary>
    public async Task<ResolvedIntercompanyAccountingArrangementDto> GetExactAsync(string tenant, Guid arrangement,
        Guid revision, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = (tenant, arrangement, revision, (DateOnly?)null);
        if (!_resolved.TryGetValue(key, out var resolved))
            _resolved[key] = resolved = await arrangements.GetApprovedRevisionAsync(tenant, arrangement, revision, ct).ConfigureAwait(false);
        return resolved;
    }
}
