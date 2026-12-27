using BenchmarkDotNet.Attributes;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Strategies.Services;

namespace Meridian.Benchmarks;

/// <summary>
/// Measures <see cref="StrategyPositionAccountingProjector.Project"/>, which every strategy-run
/// ledger, portfolio and reconciliation read runs through <c>LedgerReadService.BuildSummaryAsync</c>.
/// </summary>
/// <remarks>
/// The synthetic run holds <see cref="SymbolCount"/> long positions in one account, each opened and
/// added to by <see cref="JournalsPerSymbol"/> trade journals interleaved by day, plus one versioned
/// split receipt per tenth symbol. Every position account carries complete native-unit and currency
/// evidence, so the projector does its full per-account work. The result is folded into a hash
/// only so the measured output is not discarded; equivalence is proven by
/// <c>StrategyPositionAccountingProjectorEquivalenceTests</c>, not by this value.
/// </remarks>
[MemoryDiagnoser]
public class StrategyPositionAccountingBenchmarks
{
    private const string Account = "synthetic-position-account";
    private IReadOnlyList<JournalEntry> _journals = [];
    private AssetEventCashFlow[] _receipts = [];

    [Params(100, 500, 2_000)]
    public int SymbolCount { get; set; }

    [Params(20)]
    public int JournalsPerSymbol { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var ledger = new Meridian.Ledger.Ledger(LedgerPolicy.Trading());
        var start = new DateTimeOffset(2026, 1, 2, 14, 30, 0, TimeSpan.Zero);
        for (var day = 0; day < JournalsPerSymbol; day++)
        {
            for (var index = 0; index < SymbolCount; index++)
            {
                var symbol = Symbol(index);
                SecurityTradePosting[] legs = [new(SecurityTradePostingKind.OpenLong, 10m, 1_000m + index + day * 0.25m)];
                var metadata = SecurityTradePositionEvidence.WithPostings(
                    new(Symbol: symbol, FinancialAccountId: Account), legs, SecurityLotUnitKind.Shares, 1m);
                var lines = legs.SelectMany(leg => SecurityTradePostingProjector.Project(
                    leg, LedgerSecurityKey.From(metadata.SecurityId, symbol), Account)).ToArray();
                ledger.PostLines(start.AddDays(day).AddSeconds(index), $"Synthetic buy {symbol}", lines, metadata);
            }
        }

        _journals = ledger.Journal;
        _receipts = Enumerable.Range(0, SymbolCount)
            .Where(static index => index % 10 == 0)
            .Select(index => new AssetEventCashFlow(start.AddDays(JournalsPerSymbol + 1), 0m, Symbol(index),
                AssetEventType.Split, 10L * JournalsPerSymbol, 0m, PositionFactor: 2m)
            {
                AccountId = Account,
                PositionEvidenceVersion = 1,
                QuantityUnit = SecurityLotUnitKind.Shares,
                LotMultiplier = 1m,
                FunctionalCurrency = "USD"
            })
            .ToArray();
    }

    [Benchmark]
    public int Project() => Checksum(StrategyPositionAccountingProjector.Project(_journals, _receipts));

    private static int Checksum(IReadOnlyList<StrategyPositionAccountingEvidence> positions)
    {
        var hash = new HashCode();
        foreach (var position in positions)
        {
            hash.Add(position.Symbol);
            hash.Add(position.SecurityId);
            hash.Add(position.Quantity);
            hash.Add(position.MonetaryBasis);
            hash.Add(position.CoverageFailure);
            hash.Add(position.EvidenceReferences?.Count ?? -1);
            hash.Add(position.Currency);
        }

        return hash.ToHashCode();
    }

    private static string Symbol(int index) => $"SYN{index:D5}";
}
