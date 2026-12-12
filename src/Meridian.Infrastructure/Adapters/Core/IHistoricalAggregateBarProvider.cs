using Meridian.Domain.Models;

namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>
/// Optional historical-provider seam for intraday aggregate bars.
/// Providers that only support daily bars do not need to implement this contract.
/// </summary>
public interface IHistoricalAggregateBarProvider
{
    /// <summary>
    /// Granularities the provider can serve for aggregate-bar backfill.
    /// </summary>
    IReadOnlyList<DataGranularity> SupportedGranularities { get; }

    /// <summary>
    /// Whether this feed emits intervals aligned to regular-session open, with the final interval
    /// clipped to session close. Derived bars that can conceal missing source intervals are excluded.
    /// </summary>
    bool UsesRegularSessionIntervals(DataGranularity granularity) => false;

    /// <summary>
    /// Fetch aggregate bars for the requested symbol and granularity.
    /// </summary>
    Task<IReadOnlyList<AggregateBar>> GetAggregateBarsAsync(
        string symbol,
        DataGranularity granularity,
        DateOnly? from,
        DateOnly? to,
        CancellationToken ct = default);
}
