namespace Meridian.Storage.Lifecycle;

/// <summary>Optional legacy evidence anchoring during authorized enforcement only.</summary>
public interface IMarketDataDependencyCheckpoint
{
    Task EnsureContinuityAsync(CancellationToken ct);
}

/// <summary>
/// Authorities the Meridian host must consult before disposing of market data. Registering
/// another source cannot stand in for either research manifests or strategy-run history.
/// </summary>
public static class MarketDataDependencyCoverage
{
    public const string StrategyBuilderResearch = "strategy-builder-research";
    public const string ResearchWorkingSets = "Research working sets";
    public const string StrategyRunHistory = "strategy-run-history";

    /// <summary>
    /// Keep every registered source in the assessment. Missing or ambiguous registrations must
    /// appear as unavailable on the preview and on each subsequent revalidation.
    /// </summary>
    public static IEnumerable<IMarketDataDependencySource> ForHost(IEnumerable<IMarketDataDependencySource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var registrations = sources.ToLookup(static source => source.Name, StringComparer.Ordinal);
        var names = registrations.Select(static group => group.Key)
            .Union([ResearchWorkingSets, StrategyRunHistory], StringComparer.Ordinal);
        foreach (var name in names)
        {
            var matches = registrations[name].ToArray();
            yield return matches.Length switch
            {
                0 => new HostSource(name, null, "This host has no registered source for this required dependency history."),
                1 => new HostSource(name, matches[0], null),
                _ => new HostSource(name, null, "Multiple sources claim this dependency history.")
            };
        }
    }

    private sealed class HostSource(string name, IMarketDataDependencySource? source, string? problem)
        : IMarketDataDependencySource, IMarketDataDependencyCheckpoint
    {
        public string Name => name;

        public Task EnsureContinuityAsync(CancellationToken ct) =>
            source is IMarketDataDependencyCheckpoint checkpoint ? checkpoint.EnsureContinuityAsync(ct) : Task.CompletedTask;

        public async Task<MarketDataDependencyScan> ScanAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (source is null)
                return MarketDataDependencyScan.Unavailable(name, problem!);

            var scan = await source.ScanAsync(ct).ConfigureAwait(false);
            if (scan?.Dependencies is null || !string.Equals(scan.SourceName, name, StringComparison.Ordinal))
                return MarketDataDependencyScan.Unavailable(name, "The registered source did not return its own dependency scan.");

            return scan;
        }
    }
}

/// <summary>
/// File.Exists and Directory.Exists report false on access errors and wrong entry types. Only a
/// genuinely absent lifecycle entry can represent an empty register. Reject detected links.
/// </summary>
internal static class LifecycleEvidencePath
{
    public static bool Exists(string path, bool directory)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }

        if ((attributes & FileAttributes.ReparsePoint) != 0 ||
            ((attributes & FileAttributes.Directory) != 0) != directory)
        {
            throw new InvalidDataException($"Lifecycle evidence '{Path.GetFileName(path)}' is a link or has the wrong entry type.");
        }

        return true;
    }
}
