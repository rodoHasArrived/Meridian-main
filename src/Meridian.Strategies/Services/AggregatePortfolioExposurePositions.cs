using Meridian.Execution.PreTradeRisk;

namespace Meridian.Strategies.Services;

/// <summary>
/// Adapts the cross-strategy aggregation service to the position source the pre-trade exposure
/// feed reads, so the enforced rules and the Portfolio workspace measure the same book.
/// </summary>
public static class AggregatePortfolioExposurePositions
{
    /// <summary>
    /// A position source that reads <paramref name="service"/> on every snapshot. The aggregated
    /// records are the exposure rows themselves, so nothing is copied or re-derived.
    /// </summary>
    public static IExposurePositionSource AsExposurePositionSource(this IAggregatePortfolioService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        return new AggregatePortfolioPositionSource(service);
    }

    private sealed class AggregatePortfolioPositionSource(IAggregatePortfolioService service) : IExposurePositionSource
    {
        public IReadOnlyList<IExposurePosition> GetExposurePositions() => service.GetAggregatedPositions();
    }
}
