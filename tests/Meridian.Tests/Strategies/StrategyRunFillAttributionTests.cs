using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>Pairs worked by hand: which orders both runs filled, and what the differences cost.</summary>
public sealed class StrategyRunFillAttributionTests
{
    private static readonly DateTimeOffset Open = new(2026, 5, 4, 14, 0, 0, TimeSpan.Zero);

    [Fact]
    public void SameFills_Agree()
    {
        var result = StrategyRunFillAttribution.Compare(
            Run(RunType.Backtest, Fill(10, 100m, 0)), Run(RunType.Paper, Fill(10, 100m, 0.005)));

        result.Status.Should().Be(StrategyRunFillComparisonStatus.Agrees);
        result.Matched.Should().Be(1);
        result.PriceEffectBasisPoints.Should().Be(0m);
    }

    [Fact]
    public void PriceEffect_IsACostOnBothSidesOfTheMarket()
    {
        // Bought 10 at 101 instead of 100 (10 worse) and sold 10 at 108 instead of 110 (20 worse):
        // 30 on 1,000 + 1,100 of backtest value, or 142.86 bp. Commissions are 2 and 1 above.
        var result = StrategyRunFillAttribution.Compare(
            Run(RunType.Backtest, Fill(10, 100m, 0, 1m), Fill(-10, 110m, 48, 1m)),
            Run(RunType.Paper, Fill(10, 101m, 1, 3m), Fill(-10, 108m, 51, 2m)));

        result.Status.Should().Be(StrategyRunFillComparisonStatus.Differences);
        result.Should().BeEquivalentTo(new
        {
            Matched = 2,
            BacktestOnly = 0,
            ObservedOnly = 0,
            PriceEffect = 30m,
            PriceEffectBasisPoints = 142.86m,
            CommissionDifference = 3m,
            UnmatchedValue = 0m,
            MedianDelaySeconds = 7200d,
            LargestDelaySeconds = 10800d
        });
        result.Detail.Should().Contain("2 hours later").And.Contain("142.86 bp worse");
    }

    [Fact]
    public void AMissedFill_DoesNotShiftThePairsAfterIt()
    {
        var result = StrategyRunFillAttribution.Compare(
            Run(RunType.Backtest, Fill(10, 100m, 0), Fill(10, 101m, 48), Fill(10, 102m, 96)),
            Run(RunType.Paper, Fill(10, 101m, 48), Fill(10, 102m, 96)));

        result.Matched.Should().Be(2);
        result.BacktestOnly.Should().Be(1);
        result.ObservedOnly.Should().Be(0);
        result.PriceEffect.Should().Be(0m);
        result.UnmatchedValue.Should().Be(1_000m);
        result.Symbols.Should().ContainSingle().Which.BacktestOnly.Should().Be(1);
    }

    [Fact]
    public void PartialFillsOfOneOrder_AreReadAtTheirAveragePrice()
    {
        var order = Guid.NewGuid();
        var result = StrategyRunFillAttribution.Compare(
            Run(RunType.Backtest, Fill(10, 101m, 0)),
            Run(RunType.Paper, Fill(4, 100m, 0) with { OrderId = order }, Fill(4, 102m, 0.01) with { OrderId = order }));

        result.Matched.Should().Be(1);
        result.QuantityDifferences.Should().Be(1);
        result.PriceEffect.Should().Be(0m);
        result.Detail.Should().Contain("1 of the pairs filled different quantities");
    }

    [Fact]
    public void FillsOutsideTheSharedDates_AreNotDifferences()
    {
        var backtest = Run(RunType.Backtest, Fill(10, 90m, -24 * 20), Fill(10, 100m, 0));
        var result = StrategyRunFillAttribution.Compare(backtest, Run(RunType.Paper, Fill(10, 100m, 0)));

        result.Status.Should().Be(StrategyRunFillComparisonStatus.Agrees);
        result.From.Should().Be(new DateOnly(2026, 5, 1));
    }

    [Fact]
    public void WhatCannotBeCompared_IsUnassessedWithTheReason()
    {
        var paper = Run(RunType.Paper, Fill(10, 100m, 0));
        var backtest = Run(RunType.Backtest, Fill(10, 100m, 0));
        var summary = backtest with { OutputMetadata = new Dictionary<string, string> { ["retainedDetail"] = "summary", ["fillCount"] = "9" } };
        var earlier = backtest with
        {
            Metrics = backtest.Metrics! with { Request = new BacktestRequest(new DateOnly(2025, 1, 1), new DateOnly(2025, 12, 31)) }
        };

        Reason(null, paper).Should().Contain("No backtest");
        Reason(summary, paper).Should().Contain("only a summary of its fills");
        Reason(earlier, paper).Should().Contain("does not cover the dates");
        Reason(Run(RunType.Backtest), Run(RunType.Paper)).Should().Contain("Neither run filled an order");

        static string Reason(StrategyRunEntry? left, StrategyRunEntry right)
        {
            var result = StrategyRunFillAttribution.Compare(left, right);
            result.Status.Should().Be(StrategyRunFillComparisonStatus.Unassessed);
            result.PriceEffect.Should().BeNull();
            return result.Detail;
        }
    }

    private static StrategyRunEntry Run(RunType type, params FillEvent[] fills) =>
        StrategyRunEntry.Start("trend", "Trend", type) with
        {
            StartedAt = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero),
            EndedAt = new DateTimeOffset(2026, 5, 20, 0, 0, 0, TimeSpan.Zero),
            Metrics = new BacktestResult(
                new BacktestRequest(new DateOnly(2026, 4, 1), new DateOnly(2026, 5, 31)),
                new HashSet<string> { "SPY" }, [], [], fills,
                PromotionTestMetrics.Create(), new global::Meridian.Ledger.Ledger(), TimeSpan.Zero, 1)
        };

    private static FillEvent Fill(long quantity, decimal price, double hours, decimal commission = 0m) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "SPY", quantity, price, commission, Open.AddHours(hours));
}

internal static class PromotionTestMetrics
{
    internal static BacktestMetrics Create() => new(
        InitialCapital: 100_000m, FinalEquity: 100_000m, GrossPnl: 0m, NetPnl: 0m, TotalReturn: 0m, AnnualizedReturn: 0m,
        SharpeRatio: 0d, SortinoRatio: 0d, CalmarRatio: 0d, MaxDrawdown: 0m, MaxDrawdownPercent: 0m, MaxDrawdownRecoveryDays: 0,
        ProfitFactor: 0d, WinRate: 0d, TotalTrades: 0, WinningTrades: 0, LosingTrades: 0, TotalCommissions: 0m,
        TotalMarginInterest: 0m, TotalShortRebates: 0m, Xirr: 0d, SymbolAttribution: new Dictionary<string, SymbolAttribution>());
}
