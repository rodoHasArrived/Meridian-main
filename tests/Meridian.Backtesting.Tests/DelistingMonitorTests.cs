using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Portfolio;
using Meridian.Backtesting.Sdk;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Direct coverage of the day-end delisting sweep: a position whose symbol stops producing data
/// is force-liquidated at the haircut last price once the grace period passes, and a liquidation
/// the account refuses is recorded and disclosed instead of ending the run.
/// </summary>
public sealed class DelistingMonitorTests
{
    private const string Account = "acct";
    private static readonly DateOnly LastData = new(2026, 3, 2);

    private static SimulatedPortfolio Portfolio(bool allowMargin, bool allowShortSelling, decimal cash = 10_000m) => new(
        [
            new FinancialAccount(Account, "Test", FinancialAccountKind.Brokerage, "Broker", cash,
                new FinancialAccountRules(AllowMargin: allowMargin, AllowShortSelling: allowShortSelling))
        ],
        Account,
        new FixedCommissionModel(0m));

    private static FillEvent Fill(string symbol, long quantity, decimal price) =>
        new(Guid.NewGuid(), Guid.NewGuid(), symbol, quantity, price, 0m, DateTimeOffset.UtcNow, Account);

    [Fact]
    public void LongPosition_PastTheGracePeriod_IsLiquidatedAtTheHaircutLastPrice()
    {
        var portfolio = Portfolio(allowMargin: false, allowShortSelling: false);
        portfolio.ProcessFill(Fill("GONE", 100, 20m));
        portfolio.UpdateLastPrice("GONE", 20m);
        var monitor = new DelistingMonitor(DelistingPolicy.LiquidateAtLastPrice, haircutPercent: 0.10m, graceDays: 5);
        monitor.RecordEvent("GONE", LastData);
        var fills = new List<FillEvent>();

        // LastData is a Monday; with no other symbol trading, weekdays stand in for sessions.
        monitor.ProcessDayEnd(LastData.AddDays(7), portfolio, [], fills, NullLogger.Instance);
        fills.Should().BeEmpty("five sessions missed is still within the grace period");

        monitor.ProcessDayEnd(LastData.AddDays(8), portfolio, [], fills, NullLogger.Instance);

        var liquidation = fills.Should().ContainSingle().Subject;
        liquidation.FilledQuantity.Should().Be(-100);
        liquidation.FillPrice.Should().Be(18m, "a long receives the last price less the 10% haircut");
        portfolio.GetCurrentPositions().Should().NotContainKey("GONE");
        monitor.Liquidations.Should().ContainSingle(item => item.Symbol == "GONE" && item.LastDataDate == LastData);
        monitor.FailedLiquidationSymbols.Should().BeEmpty();
    }

    [Fact]
    public void HoldPolicy_NeverLiquidates()
    {
        var portfolio = Portfolio(allowMargin: false, allowShortSelling: false);
        portfolio.ProcessFill(Fill("GONE", 100, 20m));
        portfolio.UpdateLastPrice("GONE", 20m);
        var monitor = new DelistingMonitor(DelistingPolicy.Hold, haircutPercent: 0.10m, graceDays: 5);
        monitor.RecordEvent("GONE", LastData);
        var fills = new List<FillEvent>();

        monitor.ProcessDayEnd(LastData.AddDays(30), portfolio, [], fills, NullLogger.Instance);

        fills.Should().BeEmpty();
        portfolio.GetCurrentPositions()["GONE"].Quantity.Should().Be(100);
    }

    [Theory]
    [InlineData(DelistingPolicy.Hold)]
    [InlineData(DelistingPolicy.LiquidateAtLastPrice)]
    public void RecordedDelisting_IsHeldThroughAGapWithLaterData_AndLiquidatedAfterTheLastDate(DelistingPolicy policy)
    {
        var portfolio = Portfolio(allowMargin: false, allowShortSelling: false);
        portfolio.ProcessFill(Fill("GONE", 100, 20m));
        portfolio.UpdateLastPrice("GONE", 20m);
        var resumes = LastData.AddDays(21);
        var monitor = new DelistingMonitor(policy, haircutPercent: 0m, graceDays: 5, delistedSymbols: ["GONE"],
            delistedDataEnds: new Dictionary<string, DateOnly> { ["GONE"] = resumes });
        monitor.RecordEvent("GONE", LastData);
        var fills = new List<FillEvent>();

        monitor.ProcessDayEnd(resumes.AddDays(-1), portfolio, [], fills, NullLogger.Instance);
        fills.Should().BeEmpty("the symbol still has data, so this gap is not the delisting");
        monitor.HeldStaleSymbols.Should().Contain("GONE", "it was marked at a stale price through the gap");

        monitor.RecordEvent("GONE", resumes);
        monitor.ProcessDayEnd(resumes.AddDays(8), portfolio, [], fills, NullLogger.Instance);
        fills.Should().ContainSingle(fill => fill.Symbol == "GONE" && fill.FilledQuantity == -100);
    }

    [Fact]
    public void RefusedLiquidation_IsRecordedAndTheRunContinues()
    {
        // A short whose cover would need margin the account does not allow: the account refuses
        // the liquidation fill before changing anything. That refusal must be disclosed, not end
        // the run, and the position stays open at its stale mark.
        var portfolio = Portfolio(allowMargin: false, allowShortSelling: true, cash: 1_000m);
        portfolio.ProcessFill(Fill("GONE", -100, 10m));
        portfolio.UpdateLastPrice("GONE", 50m);
        var monitor = new DelistingMonitor(DelistingPolicy.LiquidateAtLastPrice, haircutPercent: 0.10m, graceDays: 5);
        monitor.RecordEvent("GONE", LastData);
        var fills = new List<FillEvent>();
        var cash = portfolio.Cash;

        var sweep = () => monitor.ProcessDayEnd(LastData.AddDays(8), portfolio, [], fills, NullLogger.Instance);

        sweep.Should().NotThrow();
        fills.Should().BeEmpty();
        monitor.FailedLiquidationSymbols.Should().Contain("GONE");
        monitor.Liquidations.Should().BeEmpty();
        portfolio.GetCurrentPositions()["GONE"].Quantity.Should().Be(-100);
        portfolio.Cash.Should().Be(cash);
    }

    // backtesting-002: the grace period counted calendar days, so a market closure longer than it
    // liquidated every open position.
    [Fact]
    public void MarketWideClosure_LongerThanTheGraceInCalendarDays_DoesNotLiquidate()
    {
        var portfolio = Portfolio(allowMargin: false, allowShortSelling: false);
        portfolio.ProcessFill(Fill("SPY", 10, 100m));
        portfolio.UpdateLastPrice("SPY", 100m);
        var monitor = new DelistingMonitor(DelistingPolicy.LiquidateAtLastPrice, haircutPercent: 0m, graceDays: 5);
        var lastBeforeClosure = new DateOnly(2001, 9, 10);
        monitor.RecordEvent("SPY", lastBeforeClosure);
        monitor.RecordEvent("IBM", lastBeforeClosure);
        var fills = new List<FillEvent>();

        for (var day = lastBeforeClosure.AddDays(1); day <= new DateOnly(2001, 9, 16); day = day.AddDays(1))
            monitor.ProcessDayEnd(day, portfolio, [], fills, NullLogger.Instance);

        fills.Should().BeEmpty("the closure was four sessions, not six days of a dead symbol");
        portfolio.GetCurrentPositions().Should().ContainKey("SPY");
    }

    [Fact]
    public void SymbolSilentWhileOthersTrade_IsLiquidatedAfterTheGraceInSessions()
    {
        var portfolio = Portfolio(allowMargin: false, allowShortSelling: false);
        portfolio.ProcessFill(Fill("GONE", 100, 20m));
        portfolio.UpdateLastPrice("GONE", 20m);
        var monitor = new DelistingMonitor(DelistingPolicy.LiquidateAtLastPrice, haircutPercent: 0m, graceDays: 2);
        monitor.RecordEvent("GONE", LastData);
        var fills = new List<FillEvent>();

        // Other symbols keep trading on Tue and Wed; GONE has missed two sessions, then a third.
        monitor.RecordEvent("SPY", LastData.AddDays(1));
        monitor.RecordEvent("SPY", LastData.AddDays(2));
        monitor.ProcessDayEnd(LastData.AddDays(2), portfolio, [], fills, NullLogger.Instance);
        fills.Should().BeEmpty();

        monitor.RecordEvent("SPY", LastData.AddDays(3));
        monitor.ProcessDayEnd(LastData.AddDays(3), portfolio, [], fills, NullLogger.Instance);
        fills.Should().ContainSingle(fill => fill.Symbol == "GONE");
    }
}
