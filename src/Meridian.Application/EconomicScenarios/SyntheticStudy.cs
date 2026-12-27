using Meridian.Contracts.EconomicScenarios;

namespace Meridian.Application.EconomicScenarios;

/// <summary>Enriched mechanism checks. The frequencies and review outcomes are not field estimates.</summary>
public static class SyntheticStudy
{
    public static EconomicCase[] Cases()
    {
        var time = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        return Enumerable.Range(0, 100).Select(i =>
        {
            // Percent of $1m. A price of 99.99 gives $99,900 above the $900k threshold.
            var (a, b) = (i % 10) switch
            {
                0 => (99.99m, 100.01m), // both transfer and funding
                1 => (99.999m, 99.9999m), // near miss
                2 => (101.99m, 102.01m), // $120k to $130k, funding only
                3 => (91m, 99m), // large but still below the minimum
                4 => (102m, 115m), // large, both need funding
                5 => (100m, 100m),
                6 => (99.9m, 100m), // mandatory
                7 => (99m, 100m), // incomplete
                8 => (99m, 101m), // late
                _ => (100.001m, 100.002m)
            };
            return new EconomicCase($"case-{i:D2}", "synthetic", $"account-{i}", $"set-{i}", $"security-{i}",
                "cash-v1", $"review-{i}", time, time.AddHours(1 + i / 10), i % 10 == 6,
                new("A", a, time, time), new("B", b, time, i % 10 == 8 ? time.AddMinutes(1) : time),
                1_000_000, 900_000, 100_000, 10_000, 0,
                (i % 10) switch { 7 => null, 2 => 120_000, _ => 80_000 }, 0, 0.06m, 2, null);
        }).ToArray();
    }

    public static CaptureScore Evaluate(InvestigationQueue queue)
    {
        var labels = Enumerable.Range(0, 100).ToDictionary(i => $"case-{i:D2}", i => (i % 10) switch
        {
            0 => new[] { $"transfer-{i}", $"funding-{i}" },
            2 => new[] { $"funding-{i}" },
            _ => Array.Empty<string>()
        });
        return queue.Score(labels);
    }
}
