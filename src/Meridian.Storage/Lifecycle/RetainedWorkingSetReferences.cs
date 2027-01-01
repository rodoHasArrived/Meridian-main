namespace Meridian.Storage.Lifecycle;

/// <summary>
/// Collects working-set references for one dependency scan. Retirement ends replay permission,
/// but cannot release the independent preservation requirement of a retained result.
/// </summary>
public sealed class RetainedWorkingSetReferences
{
    private readonly Dictionary<string, string?> _references = new(StringComparer.Ordinal);
    private bool _conflict;

    /// <summary>Older evidence may name a seal without recording its dataset digest.</summary>
    public void Add(string? workingSetId, string? datasetIdentity)
    {
        if (workingSetId is null && datasetIdentity is null)
            return;

        if (workingSetId is null || !FileResearchWorkingSetStore.IsWellFormedId(workingSetId))
        {
            _conflict = true;
            return;
        }

        _references.TryGetValue(workingSetId, out var previous);
        if (previous is not null && datasetIdentity is not null && previous != datasetIdentity)
            _conflict = true;
        _references[workingSetId] = previous ?? datasetIdentity;
    }

    /// <summary>
    /// Read the register once, including its continuity check. Preserve the seal as a separate
    /// dependency so its conservative bounds never become a claim about prices used by the run.
    /// Never reuse a snapshot between preview and enforcement.
    /// </summary>
    public async Task<MarketDataDependencyScan> IncludeAsync(
        MarketDataDependencyScan scan, StorageOptions? options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_conflict)
            return Unavailable("Retained research has inconsistent or incomplete working-set references.");
        if (_references.Count == 0)
            return scan;
        if (options is null || string.IsNullOrWhiteSpace(options.RootPath))
            return Unavailable("The working-set root cannot be established for retained research.");

        ResearchWorkingSetListing listing;
        try
        {
            listing = await new FileResearchWorkingSetStore(options).ListAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return Unavailable("The working-set register cannot be read for retained research.");
        }

        if (!listing.IsComplete)
            return Unavailable("Verify the working-set register and its continuity checkpoint for retained research.");

        var manifests = listing.WorkingSets.ToDictionary(static set => set.WorkingSetId, StringComparer.Ordinal);
        var dependencies = scan.Dependencies.ToList();
        foreach (var (id, digest) in _references)
        {
            ct.ThrowIfCancellationRequested();
            if (!manifests.TryGetValue(id, out var set))
                return Unavailable($"Retained research references missing working set {id}.");
            if (digest is not null && digest != set.DatasetIdentity)
                return Unavailable($"Retained research disagrees with the dataset identity of working set {id}.");
            if (set.Layout.NamingConvention != options.NamingConvention || set.Layout.DatePartition != options.DatePartition)
                return Unavailable($"Working set {id} referenced by retained research uses a different storage layout.");

            dependencies.Add(new MarketDataDependency(
                $"retained-working-set:{id}", "retained-working-set",
                $"Retained research references {(set.IsActive ? "active" : "retired")} working set {id}.",
                set.Symbols, ResearchWorkingSetMarketDataDependencySource.EarliestSealedDay(set), set.To));
        }

        return scan with { Dependencies = dependencies };

        MarketDataDependencyScan Unavailable(string reason) => scan with
        {
            Status = MarketDataDependencyCoverageStatus.Unavailable,
            Detail = scan.Detail is null ? reason : $"{scan.Detail} {reason}"
        };
    }
}
