using BenchmarkDotNet.Attributes;
using Meridian.FSharp.Ledger;

namespace Meridian.Benchmarks;

/// <summary>
/// In-memory transfer classification. The C# baseline at 69bbe59329 is a timing reference only.
/// Dense cases deliberately differ in outcome. Greedy pairing accepts ambiguous movements.
/// </summary>
[MemoryDiagnoser]
public class TransferMatchingBenchmarks
{
    private sealed record LegacyFlow(Guid AccountId, string TransactionId, DateOnly Date, decimal Amount, bool IsTransfer);

    private readonly Guid[] _accounts = [new(1, 0, 0, new byte[8]), new(2, 0, 0, new byte[8])];
    private readonly DateOnly[] _period = [new(2026, 7, 1), new(2026, 7, 31)];
    private LegacyFlow[] _flows = [];
    private TransferLeg[] _legs = [];

    [Params(100, 1_000, 10_000)]
    public int Count { get; set; }

    [Params(false, true)]
    public bool Dense { get; set; }

    [GlobalSetup]
    public void Prepare()
    {
        _flows = Enumerable.Range(0, Count).Select(i => new LegacyFlow(
            _accounts[i % 2], $"cash-{i}", _period[0].AddDays(10 + i % 2),
            (i % 2 == 0 ? -1m : 1m) * (Dense ? 100m : 100m + i / 2), true)).ToArray();
        _legs = [.. _flows.Select(f => new TransferLeg(f.AccountId, f.TransactionId, f.Date, f.Amount, "USD", TransferEvidence.Declared))];
        if (Classify().Any(row => Dense
                ? row.Treatment is not (FlowTreatment.Ambiguous or FlowTreatment.SearchLimit)
                : row.Treatment != FlowTreatment.Internal))
            throw new InvalidOperationException("Unexpected classification of synthetic transfers.");
    }

    [Benchmark]
    public TransferDecision[] Classify() => TransferMatching.Classify("USD", _accounts, _period, _legs);

    [Benchmark(Baseline = true)]
    public int GreedyCSharp()
    {
        var pairs = new Dictionary<LegacyFlow, LegacyFlow>();
        foreach (var flow in _flows.OrderByDescending(static flow => flow.IsTransfer).ThenBy(static flow => flow.Date))
        {
            if (pairs.ContainsKey(flow) || Nearest(flow, _flows.Where(candidate => !pairs.ContainsKey(candidate))) is not { } other)
                continue;
            pairs[flow] = other;
            pairs[other] = flow;
        }

        return pairs.Count;
    }

    private static LegacyFlow? Nearest(LegacyFlow flow, IEnumerable<LegacyFlow> candidates)
        => candidates.Where(other => other.AccountId != flow.AccountId && other.Amount == -flow.Amount && flow.Amount != 0m
                && Math.Abs(other.Date.DayNumber - flow.Date.DayNumber) <= 5)
            .OrderBy(other => Math.Abs(other.Date.DayNumber - flow.Date.DayNumber))
            .ThenByDescending(static other => other.IsTransfer)
            .ThenBy(static other => other.TransactionId, StringComparer.Ordinal)
            .FirstOrDefault();
}
