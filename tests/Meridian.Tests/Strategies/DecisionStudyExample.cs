using Meridian.Strategies.DecisionAnalysis;

namespace Meridian.Tests.Strategies;

internal static class DecisionStudyExample
{
    public static DecisionStudy Create()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var first = new DateOnly(2026, 2, 1);
        var second = first.AddMonths(1);
        return new(
            new("synthetic-book", "USD", "fixture-v1", now, now.AddHours(-1), now.AddHours(1)),
            [new("large-price-gap", 0.5m, 2000, 1000, 0, 0, 50, 0),
             new("near-trigger", 0.5m, 900, -1100, 0, 0, 20, 10)],
            new("hedge", 10000,
                [new(first, 200, 20, 10, 100, 2000, 200),
                 new(second, -100, 20, 0, 0, 2500, 300)],
                [new(first, 400, 10, 40, 100, 4000, 4000),
                 new(second, -900, 10, 0, 0, 5000, 5000)]),
            new("short", 1000, 100, 94, 90, 360, 0.24m, 1, 0),
            new("cash-to-PIK", 4000, 1000, 500,
                [new(first, 5000, 0, -5500, 0.99m), new(second, 0, 5200, 0, 0.98m)]),
            new(300, 0.1m,
                [new("custody-delay", 0.04m, 100000, 0, 90000, 1000, 0),
                 new("common-outage", 0.01m, 100000, 0, 0, 1000, 1000)]));
    }
}
