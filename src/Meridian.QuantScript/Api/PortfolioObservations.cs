using Meridian.Backtesting.HoldingsRisk;

namespace Meridian.QuantScript.Api;

/// <summary>Coverage of the common daily sample used for returns, covariance and correlation.</summary>
public sealed record PortfolioCoverage(int Observations, int ExcludedIntervals, DateOnly? FirstStart, DateOnly? LastEnd)
{
    public bool HasInternalGaps { get; init; }
    public string Method => "Sample covariance (n-1), simple returns on adjacent union-calendar dates with both endpoints for every security and nonzero starting closes.";
}

internal sealed record PortfolioObservations(DateOnly[] Ends, double[][] Streams, PortfolioCoverage Coverage)
{
    internal static PortfolioObservations Align(IReadOnlyList<PriceSeries> series)
    {
        var prices = series.Select(s => s.Bars.ToDictionary(b => b.Date, b => (double)b.Close)).ToArray();
        var calendar = prices.SelectMany(p => p.Keys).Distinct().Order().ToArray();
        var steps = CommonReturnIntervals.EndIndices(calendar, prices);
        var streams = prices.Select(p => steps.Select(t =>
        {
            var start = p[calendar[t - 1]];
            return (p[calendar[t]] - start) / start;
        }).ToArray()).ToArray();
        var coverage = new PortfolioCoverage(steps.Length, Math.Max(0, calendar.Length - 1) - steps.Length,
            steps.Length == 0 ? null : calendar[steps[0] - 1],
            steps.Length == 0 ? null : calendar[steps[^1]])
        {
            HasInternalGaps = steps.Length > 1 && steps[^1] - steps[0] + 1 != steps.Length
        };
        return new PortfolioObservations([.. steps.Select(t => calendar[t])], streams, coverage);
    }
}
