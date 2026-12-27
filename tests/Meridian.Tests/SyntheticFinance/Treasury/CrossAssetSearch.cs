namespace Meridian.Tests.SyntheticFinance.Treasury;

/// <summary>Isolated B1/IT3 search reference. Quantities are common to every scenario.
/// Synthetic prices, exposures, capital rules and tenors have no execution authority.</summary>
internal static class CrossAssetSearch
{
    internal sealed record Result(int Instrument, int Size, decimal Worst, int Rejected, int Scenarios, int Tenors);

    internal static Result Run(bool incremental, bool reverse = false)
    {
        // Keep and authorized sale are distinct outside options with zero and -1 net PV.
        decimal best = Math.Max(0m, -1m);
        int winner = 0, size = 0, rejected = 0, scenarios = 0, tenors = 0;
        for (int k = 1; k <= 500; k++)
        {
            var id = reverse ? 501 - k : k;
            var unit = 10m + id % 7;
            var step = id % 13 / 10m;
            for (int n = 1; n <= 20; n++)
            {
                // Rebuild the two pre-existing positions or reuse their scoped totals.
                decimal exposure = incremental ? 50m + n * unit : 20m + 30m + Enumerable.Repeat(unit, n).Sum();
                decimal legal = 70m + n * unit;
                decimal charge = incremental ? legal * .01m + Math.Max(0m, legal - 100m) * .02m
                    : Math.Min(100m, legal) * .01m + Math.Max(0m, legal - 100m) * .03m;
                var valid = exposure <= 220m && charge <= 4.6m;
                var worst = decimal.MaxValue;
                for (int s = 0; s < 3; s++)
                {
                    scenarios++;
                    var net = (id % 23 - 5m - s * 3m) * n - 1m;
                    worst = Math.Min(net, worst);
                    for (int t = 0; t < 12; t++)
                    {
                        tenors++;
                        decimal mismatch = incremental ? t - 6m + n * step - s
                            : 100m + t + Enumerable.Repeat(step, n).Sum() - (106m + s);
                        valid &= Math.Abs(mismatch) <= 15m;
                    }
                }
                if (!valid)
                {
                    rejected++;
                    continue;
                }
                if (worst > best || (worst == best && (n < size || (n == size && id < winner))))
                    (best, size, winner) = (worst, n, id);
            }
        }
        return new(winner, size, best, rejected, scenarios, tenors);
    }
}
