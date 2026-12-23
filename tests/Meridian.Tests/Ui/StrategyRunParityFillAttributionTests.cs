using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Tests.Strategies;
using Meridian.Ui.Shared.Services;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>The run comparison pairs fills only with a parent run of the same strategy and parameters.</summary>
public sealed class StrategyRunParityFillAttributionTests
{
    private static readonly Guid Account = Guid.Parse("8c6b0029-9422-4961-ad61-a0ab6cbb242d");
    private static readonly DateTimeOffset At = new(2026, 5, 4, 14, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task LaterAndWorseFills_AreAWarningAndLeaveTheVerdictAlone()
    {
        var report = await ReportAsync("v1", "v1");

        report.Fills!.MedianDelaySeconds.Should().Be(600d);
        report.Fills.PriceEffectBasisPoints.Should().Be(50m);
        report.Checks.Single(check => check.Code == "FILL_ATTRIBUTION").Status.Should().Be("warning");
        report.Status.Should().Be("not-comparable", "fill pairs do not make two runs with different inputs comparable");
    }

    [Fact]
    public async Task DifferentStrategyVersion_PairsNothing()
    {
        var report = await ReportAsync("v1", "v2");

        report.Fills.Should().BeNull();
        report.Checks.Single(check => check.Code == "FILL_ATTRIBUTION").Status.Should().Be("unassessed");
    }

    private static async Task<StrategyRunParityReport> ReportAsync(string backtestVersion, string paperVersion)
    {
        var backtest = Run(RunType.Backtest, backtestVersion, At, 100m);
        var paper = Run(RunType.Paper, paperVersion, At.AddMinutes(10), 100.5m) with { ParentRunId = backtest.RunId };
        var store = new StrategyRunStore();
        await store.RecordRunAsync(backtest);
        await store.RecordRunAsync(paper);
        return (await new StrategyRunParityService(store).GetAsync(Account, paper.RunId))!;
    }

    private static StrategyRunEntry Run(RunType type, string version, DateTimeOffset at, decimal price) =>
        StrategyRunEntry.Start("trend", "Trend", type) with
        {
            FundAccountId = Account,
            ParameterSet = new Dictionary<string, string> { ["strategyVersion"] = version },
            StartedAt = At.AddDays(-1),
            EndedAt = At.AddDays(5),
            Metrics = new BacktestResult(new BacktestRequest(new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 31)),
                new HashSet<string> { "SPY" }, [], [], [new(Guid.NewGuid(), Guid.NewGuid(), "SPY", 10, price, 0m, at)],
                PromotionTestMetrics.Create(), new global::Meridian.Ledger.Ledger(), TimeSpan.Zero, 1)
        };
}
