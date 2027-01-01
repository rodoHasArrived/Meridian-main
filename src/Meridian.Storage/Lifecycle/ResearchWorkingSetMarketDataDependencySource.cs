using System.Text.Json.Serialization;

namespace Meridian.Storage.Lifecycle;

/// <summary>
/// Reports active research working sets as dependents of the market data they sealed, so retention
/// does not dispose of data a researcher has set aside for offline work.
/// </summary>
/// <remarks>
/// A working set's event-type restriction is not applied here: protecting every event type for its
/// symbols and dates errs toward keeping data. When any manifest cannot be read the source reports
/// <see cref="MarketDataDependencyCoverageStatus.Unavailable"/>, which makes retention preserve every
/// candidate rather than treat the unreadable working set as absent.
/// </remarks>
public sealed class ResearchWorkingSetMarketDataDependencySource(IResearchWorkingSetStore store, StorageOptions? options = null) : IMarketDataDependencySource
{
    public const string DependencyKind = "research-working-set";

    public string Name => MarketDataDependencyCoverage.ResearchWorkingSets;

    public async Task<MarketDataDependencyScan> ScanAsync(CancellationToken ct = default)
    {
        ResearchWorkingSetListing listing;
        try
        {
            listing = await store.ListAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return MarketDataDependencyScan.Unavailable(Name, ex.Message);
        }

        var dependencies = listing.WorkingSets
            .Where(static set => set.IsActive)
            .Select(static set => new MarketDataDependency(
                $"{DependencyKind}:{set.WorkingSetId}",
                DependencyKind,
                $"Research working set '{set.Name}' ({set.Symbols.Count} symbol(s), {set.From:yyyy-MM-dd} to {set.To:yyyy-MM-dd})",
                set.Symbols,
                EarliestSealedDay(set),
                set.To))
            .ToArray();
        if (!listing.IsComplete)
        {
            return new MarketDataDependencyScan(Name, MarketDataDependencyCoverageStatus.Unavailable, dependencies,
                $"{listing.Problems.Count} working-set manifest(s) cannot be read: {string.Join("; ", listing.Problems.Select(static p => $"{p.FileName}: {p.Problem}"))}");
        }

        if (options is not null && listing.WorkingSets.Any(set => set.IsActive &&
            (set.Layout.NamingConvention != options.NamingConvention || set.Layout.DatePartition != options.DatePartition)))
        {
            return new MarketDataDependencyScan(Name, MarketDataDependencyCoverageStatus.Unavailable, dependencies,
                "An active working set was sealed under a different file layout. The host cannot match partitions reliably.");
        }

        return new MarketDataDependencyScan(Name, MarketDataDependencyCoverageStatus.Complete, dependencies);
    }

    /// <summary>
    /// The earliest day the working set needs kept: its range start, or the start of an earlier
    /// sealed partition carried into the range, whichever is earlier.
    /// </summary>
    internal static DateOnly EarliestSealedDay(ResearchWorkingSetManifest set) =>
        set.Entries
            .Where(static entry => entry.PeriodStart is not null)
            .Select(static entry => entry.PeriodStart!.Value)
            .Append(set.From)
            .Min();
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(ResearchWorkingSetManifest))]
internal partial class ResearchWorkingSetJsonContext : JsonSerializerContext;
