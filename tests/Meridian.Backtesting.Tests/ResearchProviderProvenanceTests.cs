using FluentAssertions;
using Meridian.Backtesting.Sdk;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// A research receipt must say truthfully what its run retained: a run over a sealed working set
/// is reproducible by re-running it, while a run over the live data root pinned no revision.
/// </summary>
public sealed class ResearchProviderProvenanceTests
{
    private const string SealedDataset = "0f3c2a5e8d1b4c7a9e6f2d0b8a4c6e1f3d5b7a9c2e4f6a8b0d1c3e5f7a9b2c4d";

    private static readonly BacktestRequest Request = new(new DateOnly(2026, 1, 2), new DateOnly(2026, 3, 31), ["SPY"]);

    [Fact]
    public void LiveDataRootRunSaysItsDataRevisionWasNotPinned()
    {
        var receipt = ResearchProviderProvenance.Create(Request, DateTimeOffset.UtcNow.AddSeconds(-1), DateTimeOffset.UtcNow);

        receipt.ReproductionUnavailableReason.Should().Be(ResearchProviderProvenance.UnpinnedDataRevision);
    }

    [Fact]
    public void SealedWorkingSetRunPointsToItsWorkingSetInsteadOfClaimingNothingWasRetained()
    {
        var receipt = ResearchProviderProvenance.Create(Request, DateTimeOffset.UtcNow.AddSeconds(-1), DateTimeOffset.UtcNow,
            datasetIdentity: SealedDataset);

        receipt.ReproductionUnavailableReason.Should().Be(ResearchProviderProvenance.SealedDatasetReplay);
        receipt.ReproductionUnavailableReason.Should().NotContain("not retained");
    }

    [Fact]
    public void WorkerReceiptKeepsTheSealedWorkingSetReasonAtTheHostBoundary()
    {
        var ended = DateTimeOffset.UtcNow;
        var worker = ResearchProviderProvenance.Create(Request, ended.AddSeconds(-1), ended,
            new Dictionary<string, long> { ["alpaca"] = 3 }, preflightEnabled: true);
        var result = Result(worker, new ResearchWorkingSetEvidence(
            "ws-1", "Q1 equities", SealedDataset, ended.AddDays(-1), ended, 3, [], "unknown"));

        ResearchProviderProvenance.FromWorkerResult(result, ended).ReproductionUnavailableReason
            .Should().Be(ResearchProviderProvenance.SealedDatasetReplay);
        ResearchProviderProvenance.FromWorkerResult(result with { ProviderProvenance = null }, ended).ReproductionUnavailableReason
            .Should().Be(ResearchProviderProvenance.SealedDatasetReplay);
    }

    private static BacktestResult Result(Meridian.Contracts.Operations.ProviderProvenanceReceipt receipt, ResearchWorkingSetEvidence workingSet)
    {
        var metrics = new BacktestMetrics(
            InitialCapital: 100_000m, FinalEquity: 100_000m, GrossPnl: 0m, NetPnl: 0m,
            TotalReturn: 0m, AnnualizedReturn: 0m, SharpeRatio: 0, SortinoRatio: 0,
            CalmarRatio: 0, MaxDrawdown: 0m, MaxDrawdownPercent: 0m, MaxDrawdownRecoveryDays: 0,
            ProfitFactor: 0, WinRate: 0, TotalTrades: 0, WinningTrades: 0, LosingTrades: 0,
            TotalCommissions: 0m, TotalMarginInterest: 0m, TotalShortRebates: 0m, Xirr: 0,
            SymbolAttribution: new Dictionary<string, SymbolAttribution>());
        return new BacktestResult(
            Request: Request,
            Universe: new HashSet<string>(["SPY"]),
            Snapshots: [],
            CashFlows: [],
            Fills: [],
            Metrics: metrics,
            Ledger: new Meridian.Ledger.Ledger(),
            ElapsedTime: TimeSpan.FromSeconds(1),
            TotalEventsProcessed: 3)
        {
            ProviderProvenance = receipt,
            ResearchWorkingSet = workingSet
        };
    }
}
