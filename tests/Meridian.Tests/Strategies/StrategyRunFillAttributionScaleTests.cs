using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// Financial and ordering contracts for wide fill comparisons. Expected amounts follow the stated
/// trades, not another pairing implementation; these are correctness tests without timing budgets.
/// </summary>
public sealed class StrategyRunFillAttributionScaleTests
{
    private static readonly DateTimeOffset At = new(2026, 5, 4, 14, 0, 0, TimeSpan.Zero);
    private static readonly Guid Account = Id(900_001);

    [Fact]
    public void Compare_MultipleSymbolsAndBothSides_RetainsCostsQuantitiesAndUnmatchedValue()
    {
        // ALPHA: buy costs 10, sell costs 16 on the shared 8 shares. BETA saves 4.
        // Shared reference notional is 1,000 + 880 + 400 = 2,280; 22 / 2,280 = 96.49 bp.
        var expected = Run("multi-backtest", RunType.Backtest,
            Fill(1, "ALPHA", 10, 100m, commission: 1m),
            Fill(2, "ALPHA", -10, 110m, At.AddDays(2), 1m),
            Fill(3, "BETA", 8, 50m, commission: 0.4m),
            Fill(4, "GAMMA", 2, 25m));
        var actual = Run("multi-paper", RunType.Paper,
            Fill(5, " alpha ", 10, 101m, At.AddHours(1), 3m),
            Fill(6, "ALPHA", -8, 108m, At.AddDays(2).AddHours(1), 2m),
            Fill(7, "beta", 8, 49.5m, At.AddMinutes(30), 0.6m),
            Fill(8, "DELTA", -3, 40m));

        var result = StrategyRunFillAttribution.Compare(expected, actual);

        result.Should().BeEquivalentTo(new
        {
            Status = StrategyRunFillComparisonStatus.Differences,
            Matched = 3,
            BacktestOnly = 1,
            ObservedOnly = 1,
            QuantityDifferences = 1,
            PriceEffect = 22m,
            PriceEffectBasisPoints = 96.49m,
            CommissionDifference = 3.2m,
            UnmatchedValue = 170m,
            MedianDelaySeconds = 3600d,
            LargestDelaySeconds = 3600d
        });
        result.Symbols.Should().Equal(
            new StrategyRunFillSymbolComparison("DELTA", 0, 0, 1, 0m),
            new StrategyRunFillSymbolComparison("GAMMA", 0, 1, 0, 0m),
            new StrategyRunFillSymbolComparison("ALPHA", 2, 0, 0, 26m),
            new StrategyRunFillSymbolComparison("BETA", 1, 0, 0, -4m));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(64)]
    [InlineData(257)]
    public void Compare_WideUniverse_PreservesIndependentlyCalculatedTotals(int symbols)
    {
        var expected = new List<FillEvent>();
        var actual = new List<FillEvent>();
        for (var index = symbols - 1; index >= 0; index--)
        {
            var symbol = $"S{index:D3}";
            expected.Add(Fill(index * 4 + 1, symbol, 10, 100m, commission: 1m));
            expected.Add(Fill(index * 4 + 2, symbol, -10, 110m, At.AddDays(2), 1m));
            actual.Add(Fill(index * 4 + 3, symbol, 10, 101m, At.AddSeconds(60), 3m));
            actual.Add(Fill(index * 4 + 4, symbol, -10, 108m, At.AddDays(2).AddSeconds(60), 2m));
        }

        var result = StrategyRunFillAttribution.Compare(
            Run("wide-backtest", RunType.Backtest, [.. expected]),
            Run("wide-paper", RunType.Paper, [.. actual]));

        // Each independent symbol costs 10 on the buy and 20 on the sell, plus 3 in fees.
        result.Matched.Should().Be(2 * symbols);
        result.BacktestOnly.Should().Be(0);
        result.ObservedOnly.Should().Be(0);
        result.QuantityDifferences.Should().Be(0);
        result.PriceEffect.Should().Be(30m * symbols);
        result.PriceEffectBasisPoints.Should().Be(142.86m);
        result.CommissionDifference.Should().Be(3m * symbols);
        result.UnmatchedValue.Should().Be(0m);
        result.MedianDelaySeconds.Should().Be(60d);
        result.Symbols.Should().Equal(Enumerable.Range(0, Math.Min(10, symbols))
            .Select(index => new StrategyRunFillSymbolComparison($"S{index:D3}", 2, 0, 0, 30m)));
    }

    [Fact]
    public void Compare_PartialsAndEmptyOrderIds_PreservesWeightedPricesAndSeparateDecisions()
    {
        var partialOrder = Id(5000);
        var result = StrategyRunFillAttribution.Compare(
            Run("partial-backtest", RunType.Backtest,
                Fill(1, "A", 10, 101m, commission: 1m),
                Fill(2, "B", 5, 20m, orderId: Guid.Empty),
                Fill(3, "B", 7, 22m, At.AddDays(2), orderId: Guid.Empty)),
            Run("partial-paper", RunType.Paper,
                Fill(4, "A", 4, 100m, commission: 0.4m, orderId: partialOrder),
                Fill(5, "A", 6, 102m, At.AddMinutes(1), 0.6m, partialOrder),
                Fill(6, "B", 5, 20m, orderId: Guid.Empty),
                Fill(7, "B", 7, 22m, At.AddDays(2), orderId: Guid.Empty)));

        // A's average is (4 * 100 + 6 * 102) / 10 = 101.2, costing 2 on 10 shares.
        // B's distinct fill IDs remain two decisions despite both missing their order ID.
        result.Matched.Should().Be(3);
        result.QuantityDifferences.Should().Be(0);
        result.BacktestOnly.Should().Be(0);
        result.ObservedOnly.Should().Be(0);
        result.PriceEffect.Should().Be(2m);
        result.PriceEffectBasisPoints.Should().Be(15.82m);
        result.CommissionDifference.Should().Be(0m);
        result.MedianDelaySeconds.Should().Be(0d, "a partial order retains its earliest fill time");
    }

    [Fact]
    public void Compare_ReusedOrderIdAcrossSymbolsAndSides_KeepsEachDecisionSeparate()
    {
        var order = Id(7000);
        var fills = new[]
        {
            Fill(1, "A", 5, 100m, orderId: order),
            Fill(2, "A", -5, 110m, orderId: order),
            Fill(3, "B", 5, 50m, orderId: order)
        };

        var result = StrategyRunFillAttribution.Compare(
            Run("identity-backtest", RunType.Backtest, fills),
            Run("identity-paper", RunType.Paper, fills.Reverse().ToArray()));

        result.Status.Should().Be(StrategyRunFillComparisonStatus.Agrees);
        result.Matched.Should().Be(3);
        result.Symbols.Should().Equal(
            new StrategyRunFillSymbolComparison("A", 2, 0, 0, 0m),
            new StrategyRunFillSymbolComparison("B", 1, 0, 0, 0m));
    }

    [Theory]
    [InlineData(-1, 0, true)]
    [InlineData(1, 0, true)]
    [InlineData(-1, 1, false)]
    [InlineData(1, 1, false)]
    public void Compare_OneDayPairingBoundary_IsInclusiveInEitherDirection(int direction, int extraTicks, bool matches)
    {
        var result = StrategyRunFillAttribution.Compare(
            Run("boundary-backtest", RunType.Backtest, Fill(1, "A", 10, 100m)),
            Run("boundary-paper", RunType.Paper,
                Fill(2, "A", 10, 100m, At.AddDays(direction).AddTicks(direction * extraTicks))));

        result.Matched.Should().Be(matches ? 1 : 0);
        result.BacktestOnly.Should().Be(matches ? 0 : 1);
        result.ObservedOnly.Should().Be(matches ? 0 : 1);
        result.UnmatchedValue.Should().Be(matches ? 0m : 2000m);
        result.PriceEffect.Should().Be(matches ? 0m : (decimal?)null);
        result.MedianDelaySeconds.Should().Be(matches ? direction * 86_400d : (double?)null);
    }

    [Fact]
    public void Compare_EqualTimes_SortsByQuantityThenPriceBeforePairing()
    {
        var result = StrategyRunFillAttribution.Compare(
            Run("sort-backtest", RunType.Backtest,
                Fill(1, "A", 10, 101m), Fill(2, "A", 5, 100m), Fill(3, "A", 10, 100m)),
            Run("sort-paper", RunType.Paper,
                Fill(4, "A", 10, 100m), Fill(5, "A", 10, 101m), Fill(6, "A", 5, 100m)));

        result.Status.Should().Be(StrategyRunFillComparisonStatus.Agrees);
        result.Matched.Should().Be(3);
        result.QuantityDifferences.Should().Be(0);
        result.PriceEffect.Should().Be(0m);
    }

    [Fact]
    public void Compare_EqualSortKeys_PreservesFirstRetainedDecision()
    {
        var result = StrategyRunFillAttribution.Compare(
            Run("tie-backtest", RunType.Backtest,
                Fill(1, "A", 10, 100m, commission: 1m), Fill(2, "A", 10, 100m, commission: 9m)),
            Run("tie-paper", RunType.Paper, Fill(3, "A", 10, 100m, commission: 3m)));

        result.Matched.Should().Be(1);
        result.BacktestOnly.Should().Be(1);
        result.CommissionDifference.Should().Be(2m, "the first of equal sort keys supplies the paired commission");
        result.UnmatchedValue.Should().Be(1000m);
    }

    [Fact]
    public void Compare_EqualMagnitudeEarlyAndLateFills_RetainsNegativeLargestDelayTie()
    {
        var result = StrategyRunFillAttribution.Compare(
            Run("delay-backtest", RunType.Backtest, Fill(1, "A", 1, 100m), Fill(2, "B", 1, 100m)),
            Run("delay-paper", RunType.Paper,
                Fill(3, "B", 1, 100m, At.AddMinutes(5)), Fill(4, "A", 1, 100m, At.AddMinutes(-5))));

        result.Matched.Should().Be(2);
        result.MedianDelaySeconds.Should().Be(0d);
        result.LargestDelaySeconds.Should().Be(-300d);
    }

    [Fact]
    public void Compare_UnmatchedAndUnavailableEvidence_DoesNotInventZeroPairedMeasurements()
    {
        var expected = Run("missing-backtest", RunType.Backtest, Fill(1, "A", 1, 100m));
        var actual = Run("missing-paper", RunType.Paper, Fill(2, "B", 2, 50m));

        var unmatched = StrategyRunFillAttribution.Compare(expected, actual);
        unmatched.Matched.Should().Be(0);
        unmatched.PriceEffect.Should().BeNull();
        unmatched.PriceEffectBasisPoints.Should().BeNull();
        unmatched.CommissionDifference.Should().BeNull();
        unmatched.MedianDelaySeconds.Should().BeNull();
        unmatched.LargestDelaySeconds.Should().BeNull();
        unmatched.UnmatchedValue.Should().Be(200m);

        var unavailable = expected with
        {
            OutputMetadata = new Dictionary<string, string> { ["retainedDetail"] = "summary", ["fillCount"] = "5" }
        };
        var unknown = StrategyRunFillAttribution.Compare(unavailable, actual);
        unknown.Status.Should().Be(StrategyRunFillComparisonStatus.Unassessed);
        unknown.PriceEffect.Should().BeNull();
        unknown.UnmatchedValue.Should().BeNull();

        var zero = StrategyRunFillAttribution.Compare(expected,
            Run("zero-paper", RunType.Paper, Fill(3, "A", 1, 100m)));
        zero.Matched.Should().Be(1);
        zero.PriceEffect.Should().Be(0m);
        zero.PriceEffectBasisPoints.Should().Be(0m);
        zero.CommissionDifference.Should().Be(0m);
    }

    [Fact]
    public void Compare_MoreThanTenSymbols_RanksUnmatchedThenAbsoluteCostThenOrdinalSymbol()
    {
        var expected = new List<FillEvent> { Fill(100, "ZZZ", 1, 100m) };
        var actual = new List<FillEvent>();
        for (var index = 11; index >= 0; index--)
        {
            var symbol = $"A{index:D2}";
            expected.Add(Fill(index * 2 + 1, symbol, 1, 100m));
            actual.Add(Fill(index * 2 + 2, symbol, 1, index == 11 ? 110m : index == 0 ? 99m : 101m));
        }

        var result = StrategyRunFillAttribution.Compare(
            Run("rank-backtest", RunType.Backtest, [.. expected]),
            Run("rank-paper", RunType.Paper, [.. actual]));

        result.Matched.Should().Be(12);
        result.BacktestOnly.Should().Be(1);
        result.PriceEffect.Should().Be(19m);
        result.Symbols!.Select(row => row.Symbol).Should().Equal(
            "ZZZ", "A11", "A00", "A01", "A02", "A03", "A04", "A05", "A06", "A07");
        result.Symbols!.Single(row => row.Symbol == "A00").PriceEffect.Should().Be(-1m);
    }

    [Fact]
    public void Compare_SubPennyEffects_RoundsOnlyAfterEachRequiredAggregation()
    {
        var result = StrategyRunFillAttribution.Compare(
            Run("round-backtest", RunType.Backtest,
                Fill(1, "A", 1, 1m), Fill(2, "A", 1, 1m), Fill(3, "A", 1, 1m), Fill(4, "B", 1, 1m)),
            Run("round-paper", RunType.Paper,
                Fill(5, "A", 1, 1.005m, commission: 0.005m),
                Fill(6, "A", 1, 1.005m, commission: 0.005m),
                Fill(7, "A", 1, 1.005m, commission: 0.005m),
                Fill(8, "B", 1, 0.995m, commission: 0.005m)));

        // Three +0.005 effects and one -0.005 effect total 0.01 on reference value 4, or 25 bp.
        // A rounds from 0.015 to 0.02; B rounds from -0.005 to 0.00 (midpoint to even).
        result.PriceEffect.Should().Be(0.01m);
        result.PriceEffectBasisPoints.Should().Be(25m);
        result.CommissionDifference.Should().Be(0.02m);
        result.Symbols.Should().Equal(
            new StrategyRunFillSymbolComparison("A", 3, 0, 0, 0.02m),
            new StrategyRunFillSymbolComparison("B", 1, 0, 0, 0m));
    }

    [Fact]
    public async Task Compare_ConcurrentIndependentRuns_DoesNotShareSummariesOrMutateInputs()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var cases = Enumerable.Range(0, 24).Select(index =>
        {
            var symbol = $"RUN{index:D2}";
            var expected = new[] { Fill(index * 2 + 1, symbol, 10, 100m) };
            var actual = new[] { Fill(index * 2 + 2, symbol, 10, 100m + index / 100m) };
            return (Index: index, Symbol: symbol, Expected: expected, Actual: actual,
                ExpectedSnapshot: expected.ToArray(), ActualSnapshot: actual.ToArray());
        }).ToArray();

        var results = await Task.WhenAll(cases.Select(item => Task.Run(() =>
            StrategyRunFillAttribution.Compare(
                Run($"parallel-backtest-{item.Index}", RunType.Backtest, item.Expected),
                Run($"parallel-paper-{item.Index}", RunType.Paper, item.Actual)), timeout.Token))).WaitAsync(timeout.Token);

        for (var index = 0; index < cases.Length; index++)
        {
            results[index].Matched.Should().Be(1);
            results[index].PriceEffect.Should().Be(index / 10m);
            results[index].Symbols.Should().ContainSingle().Which.Should().Be(
                new StrategyRunFillSymbolComparison(cases[index].Symbol, 1, 0, 0, index / 10m));
            cases[index].Expected.Should().Equal(cases[index].ExpectedSnapshot);
            cases[index].Actual.Should().Equal(cases[index].ActualSnapshot);
        }
    }

    [Fact]
    public async Task GetAsync_RealParityConsumer_PreservesFinancialWarningAndAccountBoundary()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var (backtest, paper) = ConsumerRuns();
        var store = new StrategyRunStore();
        await store.RecordRunAsync(backtest, timeout.Token).WaitAsync(timeout.Token);
        await store.RecordRunAsync(paper, timeout.Token).WaitAsync(timeout.Token);
        var service = new StrategyRunParityService(store);

        var report = await service.GetAsync(Account, paper.RunId, timeout.Token).WaitAsync(timeout.Token);

        report.Should().NotBeNull();
        report!.Fills!.PriceEffect.Should().Be(30m);
        report.Fills.PriceEffectBasisPoints.Should().Be(142.86m);
        report.Checks.Single(check => check.Code == "FILL_ATTRIBUTION").Status.Should().Be("warning");
        report.Status.Should().Be("not-comparable", "matching decisions do not establish controlled inputs or authorization");
        (await service.GetAsync(Id(900_002), paper.RunId, timeout.Token).WaitAsync(timeout.Token)).Should().BeNull();

        var foreignStore = new StrategyRunStore();
        await foreignStore.RecordRunAsync(backtest with { FundAccountId = Id(900_002) }, timeout.Token).WaitAsync(timeout.Token);
        await foreignStore.RecordRunAsync(paper, timeout.Token).WaitAsync(timeout.Token);
        var foreignParent = await new StrategyRunParityService(foreignStore)
            .GetAsync(Account, paper.RunId, timeout.Token).WaitAsync(timeout.Token);
        foreignParent!.BaselineRunId.Should().BeNull();
        foreignParent.Fills.Should().BeNull();
        foreignParent.Checks.Single(check => check.Code == "FILL_ATTRIBUTION").Status.Should().Be("unassessed");
    }

    [Fact]
    public async Task EvaluateAsync_RealPromotionConsumer_DisclosesCostWithoutCreatingAuthority()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var (backtest, paper) = ConsumerRuns();
        var store = new StrategyRunStore();
        await store.RecordRunAsync(backtest, timeout.Token).WaitAsync(timeout.Token);
        await store.RecordRunAsync(paper, timeout.Token).WaitAsync(timeout.Token);
        var decisions = Substitute.For<IPromotionRecordStore>();
        decisions.LoadAllAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<StrategyPromotionRecord>());
        var service = new PromotionService(store, new BacktestToLivePromoter(), decisions, NullLogger<PromotionService>.Instance);

        var evaluation = await service.EvaluateAsync(paper.RunId, ct: timeout.Token).WaitAsync(timeout.Token);

        var disclosure = evaluation.Disclosures.Single(item => item.Code == PromotionDisclosureCodes.FillParity);
        disclosure.RequiresAcknowledgement.Should().BeTrue();
        disclosure.Detail.Should().Contain("2 filled orders pair").And.Contain("142.86 bp worse").And.Contain(backtest.RunId);
        evaluation.IsEligible.Should().BeFalse("the fixture supplies no authority for live trading");
        await decisions.DidNotReceiveWithAnyArgs().AppendAsync(default!, default);
        await decisions.DidNotReceiveWithAnyArgs().ReserveFirstDecisionAsync(default!, default);
    }

    private static (StrategyRunEntry Backtest, StrategyRunEntry Paper) ConsumerRuns()
    {
        var backtest = Run("consumer-backtest", RunType.Backtest,
            Fill(1, "A", 10, 100m), Fill(2, "B", -10, 110m));
        var paper = Run("consumer-paper", RunType.Paper,
            Fill(3, "A", 10, 101m), Fill(4, "B", -10, 108m)) with
        { ParentRunId = backtest.RunId };
        return (backtest.WithStrategyArtifact("sa1-" + new string('a', 64)),
            paper.WithStrategyArtifact("sa1-" + new string('a', 64)));
    }

    private static StrategyRunEntry Run(string runId, RunType type, params FillEvent[] fills) =>
        StrategyRunEntry.Start("fill-attribution-scale", "Fill attribution scale", type, runId) with
        {
            FundAccountId = Account,
            ParameterSet = new Dictionary<string, string> { ["strategyVersion"] = "v1" },
            StartedAt = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero),
            EndedAt = new DateTimeOffset(2026, 5, 20, 0, 0, 0, TimeSpan.Zero),
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            Metrics = new BacktestResult(
                new BacktestRequest(new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 20)),
                fills.Select(fill => fill.Symbol.Trim().ToUpperInvariant()).ToHashSet(StringComparer.Ordinal),
                [], [], fills, PromotionTestMetrics.Create(), new global::Meridian.Ledger.Ledger(), TimeSpan.Zero, 1)
        };

    private static FillEvent Fill(int identity, string symbol, long quantity, decimal price,
        DateTimeOffset? at = null, decimal commission = 0m, Guid? orderId = null) =>
        new(Id(identity), orderId ?? Id(identity + 100_000), symbol, quantity, price, commission, at ?? At);

    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);
}
