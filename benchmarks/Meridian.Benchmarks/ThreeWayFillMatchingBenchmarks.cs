using BenchmarkDotNet.Attributes;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Services;

namespace Meridian.Benchmarks;

/// <summary>
/// Fill-level three-way reconciliation over one account's fills. Each source holds
/// <see cref="FillsPerSide"/> fills across 200 symbols in one trading session: 40% carry the broker
/// activity id on both sides, 30% pair by client order id (some as partial fills), 30% are streamed
/// fills with neither id that pair on economics, and about 2% of each side has no counterpart.
/// Seed 42, so every run compares the same population.
/// </summary>
[MemoryDiagnoser]
public class ThreeWayFillMatchingBenchmarks
{
    private static readonly DateTimeOffset SessionOpen = new(2026, 11, 13, 14, 30, 0, TimeSpan.Zero);
    private ThreeWaySourceSnapshotDto _ledger = null!;
    private ThreeWaySourceSnapshotDto _broker = null!;

    [Params(1_000, 10_000)]
    public int FillsPerSide;

    [GlobalSetup]
    public void Setup() => (_ledger, _broker) = CreateWorkload(FillsPerSide);

    [Benchmark]
    public int Match() => ThreeWayFillMatcher.Match(_ledger, _broker, 0.01m, 0.01m, TimeSpan.FromMinutes(5)).Count;

    internal static (ThreeWaySourceSnapshotDto Ledger, ThreeWaySourceSnapshotDto Broker) CreateWorkload(int fillsPerSide)
    {
        var random = new Random(42);
        var ledger = new List<ThreeWayFillDto>(fillsPerSide);
        var broker = new List<ThreeWayFillDto>(fillsPerSide);
        for (var i = 0; i < fillsPerSide; i++)
        {
            var symbol = $"SYM{random.Next(200):D3}";
            var side = random.Next(2) == 0 ? "Buy" : "Sell";
            var quantity = random.Next(1, 10) * 100m;
            var price = 10m + random.Next(0, 50_000) / 100m;
            // A 6.5-hour session, so most symbols carry several fills inside any five-minute window.
            var executed = SessionOpen.AddSeconds(random.Next(0, 23_400));
            var kind = random.Next(100);
            var activityId = kind < 40 ? $"act-{i:D7}" : null;
            var clientOrderId = kind is >= 40 and < 70 ? $"client-{i / 2:D7}" : null;
            var ledgerFill = new ThreeWayFillDto($"fill-{i:D7}", symbol, side, quantity, price, 1m, executed, $"journal:{i}")
            {
                BrokerActivityId = activityId,
                ClientOrderId = clientOrderId,
                JournalEntryIds = [$"journal-{i:D7}"]
            };
            var brokerFill = new ThreeWayFillDto($"broker-{i:D7}", symbol, side, quantity,
                price + random.Next(-1, 2) / 1000m, 1m, executed.AddSeconds(random.Next(-20, 21)), $"activity:{i}")
            {
                BrokerActivityId = activityId ?? $"stream-{i:D7}",
                ClientOrderId = clientOrderId
            };
            var unmatched = random.Next(100);
            if (unmatched != 0)
                ledger.Add(ledgerFill);
            if (unmatched != 1)
                broker.Add(brokerFill);
        }

        // Broker activity arrives in its own order, not in Meridian's posting order.
        var shuffled = broker.OrderBy(_ => random.Next()).ToArray();
        var asOf = SessionOpen.AddHours(8);
        return (Source("ledger", asOf, ledger), Source("broker", asOf, shuffled));
    }

    private static ThreeWaySourceSnapshotDto Source(string source, DateTimeOffset asOf, IReadOnlyList<ThreeWayFillDto> fills)
        => new(source, asOf, $"{source}-snapshot", 0m, [], "average-cost", [])
        {
            Fills = fills,
            FillCoverageComplete = true
        };
}
