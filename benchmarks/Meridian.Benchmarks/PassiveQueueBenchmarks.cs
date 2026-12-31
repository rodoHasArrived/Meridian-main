using BenchmarkDotNet.Attributes;
using Meridian.Backtesting.Sdk;

namespace Meridian.Benchmarks;

[MemoryDiagnoser]
public class PassiveQueueBenchmarks
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private readonly BacktestRequest _request = new(default, default, OrderBookQueueAheadFraction: 0.5m)
    {
        OrderBookReplay = new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5))
    };
    private readonly PassiveQueuePolicy[] _models = Enum.GetValues<PassiveQueueModel>()
        .Select(model => new PassiveQueuePolicy(model, 42)).ToArray();
    private readonly QueueEvent[] _tape = Enumerable.Range(0, 1000).SelectMany(i => new QueueEvent[]
    {
        new(3 * i, Start.AddSeconds(i), QueueEventKind.Add, 100, $"order-{i}"),
        new(3 * i + 1, Start.AddSeconds(i), QueueEventKind.Cancel, 30, $"order-{i}"),
        new(3 * i + 2, Start.AddSeconds(i), QueueEventKind.Trade, 70)
    }).ToArray();

    [Benchmark]
    public IReadOnlyList<QueueOutcome> CompareModels() =>
        PassiveQueueReplay.Compare(_request, Start, [100_000], _tape, _models);
}
