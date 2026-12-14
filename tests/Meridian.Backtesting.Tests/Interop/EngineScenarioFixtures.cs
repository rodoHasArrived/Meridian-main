using Meridian.Backtesting.Interop;

namespace Meridian.Backtesting.Tests.Interop;

/// <summary>Synthetic, hand-checkable scenarios. All bars are generated, never observed market data.</summary>
internal static class EngineScenarioFixtures
{
    public static ScenarioBar Bar(int day, decimal open, decimal high, decimal low, decimal close)
    {
        var session = new DateOnly(2026, 1, 5).AddDays(day);
        return new ScenarioBar(session, new DateTimeOffset(session.ToDateTime(new TimeOnly(21, 0)), TimeSpan.Zero),
            open, high, low, close, 100_000);
    }

    /// <summary>
    /// Buy 100 at bar 0's close, sell 100 at bar 2's close.
    /// Submission-bar-close expectation: buy 100.50, sell 102.40.
    /// Next-bar-midpoint expectation: buy (100.60+101.75)/2 = 101.175, sell (102.30+101.10)/2 = 101.70.
    /// </summary>
    public static EngineScenario RoundTrip(decimal perUnitCommission = 0.005m) => new(
        "round-trip-synth",
        "1",
        new ScenarioInstrument("SYNTH", null, "USD"),
        [
            Bar(0, 100.00m, 101.00m, 99.00m, 100.50m),
            Bar(1, 100.60m, 102.00m, 100.10m, 101.75m),
            Bar(2, 101.80m, 103.00m, 101.20m, 102.40m),
            Bar(3, 102.30m, 102.90m, 100.80m, 101.10m)
        ],
        [
            new ScheduledOrder(0, ScenarioOrderSide.Buy, 100m),
            new ScheduledOrder(2, ScenarioOrderSide.Sell, 100m)
        ],
        StartingCash: 100_000m,
        PerUnitCommission: perUnitCommission,
        IsSynthetic: true,
        DataProvenance: "test:EngineScenarioFixtures.RoundTrip");
}
