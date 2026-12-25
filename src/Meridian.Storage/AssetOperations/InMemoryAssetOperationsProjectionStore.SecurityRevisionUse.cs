namespace Meridian.Storage.AssetOperations;

public sealed partial class InMemoryAssetOperationsProjectionStore
{
    public Task<IReadOnlyList<Guid>> ListBooksUsingSecurityVersionAsync(
        Guid securityId, long securityVersion, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult<IReadOnlyList<Guid>>(Uses(securityId, securityVersion)
                .Select(item => item.Projection.Scope.LedgerBookId).Distinct().Order().ToArray());
    }

    public Task<IReadOnlyList<AssetAccountingEventRevisionUse>> ListBySecurityVersionAsync(
        Guid securityId, long securityVersion, IReadOnlyCollection<Guid> ledgerBookIds, int limit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ledgerBookIds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult<IReadOnlyList<AssetAccountingEventRevisionUse>>(Uses(securityId, securityVersion)
                .Where(item => ledgerBookIds.Contains(item.Projection.Scope.LedgerBookId))
                .GroupBy(item => (item.Projection.EventId, item.Projection.EventVersion))
                .Select(group => group.MaxBy(item => item.Projection.SpineVersion)!.Projection)
                .OrderByDescending(item => item.EffectiveDate).ThenBy(item => item.EventId).ThenBy(item => item.EventVersion)
                .Take(limit)
                .Select(item => new AssetAccountingEventRevisionUse(item.EventId, item.EventVersion, item.SpineVersion,
                    item.EventKind.ToString(), item.Scope.LedgerBookId, item.EffectiveDate,
                    item.PostedJournalImpact?.JournalEntryId, item.Stages.LastOrDefault()?.Stage.ToString()))
                .ToArray());
    }

    private IEnumerable<AssetAccountingEventProjectionRecord> Uses(Guid securityId, long securityVersion)
        => _assetAccountingEvents.Values.Where(item => item.Projection.Scope.SecurityId == securityId
            && item.Projection.Scope.ExpectedSecurityVersion == securityVersion);
}
