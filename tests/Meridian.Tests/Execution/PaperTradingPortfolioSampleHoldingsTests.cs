using FluentAssertions;
using Meridian.Contracts.Domain;
using Meridian.Execution.Models;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Xunit;

namespace Meridian.Tests.Execution;

public sealed class PaperTradingPortfolioSampleHoldingsTests
{
    private static readonly DateTimeOffset AsOf = new(2026, 1, 2, 21, 0, 0, TimeSpan.Zero);

    [Fact]
    public void OpensAnUntouchedBookWithTheSnapshotsExactBalances()
    {
        var portfolio = new PaperTradingPortfolio(100_000m);

        portfolio.TryOpenSampleHoldings(Snapshot(), "USD").Should().BeTrue();

        var account = portfolio.GetSingleAccountValuationSnapshot()!;
        account.Cash.Should().Be(1_000m, "the snapshot's cash is after its purchases, and the opening balance is replaced");
        account.FunctionalCurrency.Should().Be("USD");
        account.RealisedPnl.Should().Be(0m);
        account.UnrealisedPnl.Should().Be(150m);
        account.AccountingEquity.Should().Be(1_000m + (10m * 120m) + (5m * 90m));
        portfolio.SampleMarks!.AsOf.Should().Be(AsOf);
        portfolio.SampleMarks.Prices.Should().BeEquivalentTo(new Dictionary<string, decimal> { ["SPY"] = 120m, ["TLT"] = 90m });
    }

    [Fact]
    public void NeverReplacesABookThatAlreadyHoldsSomething()
    {
        var portfolio = new PaperTradingPortfolio(100_000m);
        portfolio.ApplyFill(new ExecutionReport
        {
            OrderId = "real",
            ReportType = ExecutionReportType.Fill,
            Symbol = "MSFT",
            Side = OrderSide.Buy,
            OrderStatus = OrderStatus.Filled,
            FilledQuantity = 1m,
            FillPrice = 300m
        });

        portfolio.TryOpenSampleHoldings(Snapshot(), "USD").Should().BeFalse();

        portfolio.Positions.Keys.Should().Equal("MSFT");
        portfolio.Cash.Should().Be(99_700m);
        portfolio.SampleMarks.Should().BeNull();
    }

    [Fact]
    public void RefusesASnapshotItCannotRepresentAndLeavesTheBookEmpty()
    {
        var portfolio = new PaperTradingPortfolio(100_000m);
        var unpriced = Snapshot() with { Positions = [new("SPY", 10m, 0m, 0m, 0m)] };
        var repeated = Snapshot() with { Positions = [new("SPY", 10m, 1m, 0m, 0m), new("spy", 1m, 1m, 0m, 0m)] };

        portfolio.TryOpenSampleHoldings(unpriced, "USD").Should().BeFalse();
        portfolio.TryOpenSampleHoldings(repeated, "USD").Should().BeFalse();
        portfolio.TryOpenSampleHoldings(Snapshot(), "not a currency").Should().BeFalse();

        portfolio.Positions.Should().BeEmpty();
        portfolio.Cash.Should().Be(100_000m);
    }

    private static AccountSnapshotRecord Snapshot() => new(
        "run", "account", "Sample", "Paper", Cash: 1_000m, MarginBalance: 0m, UnrealisedPnl: 150m, RealisedPnl: 0m,
        Positions: [new("SPY", 10m, 100m, 200m, 0m), new("TLT", 5m, 100m, -50m, 0m)], AsOf);
}
