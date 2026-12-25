using FluentAssertions;
using Meridian.Execution.Adapters;
using Meridian.Storage.Operations;
using Meridian.Strategies.Live;
using Meridian.Strategies.Live.Strategies;
using Meridian.Strategies.Models;
using Meridian.Strategies.Storage;
using ExecutionSdk = Meridian.Execution.Sdk;

namespace Meridian.Tests.Strategies;

public sealed partial class LiveTradingEngineTests
{
    [Fact]
    public async Task BudgetedRun_IsTrackedWhileItTrades_AndRefusedByAHostThatCannotEnforceIt()
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-run-budget-engine", Guid.NewGuid().ToString("N"));
        try
        {
            var repository = new StrategyRunStore(new FileOperationalCaseHistoryStore(root));
            var hub = new Meridian.Execution.Live.LiveMarketEventHub();
            var cache = new LiveMarketDataCache();
            var orders = new RecordingOrderManager(100m);
            var run = CreatePaperRun(BuyAndHoldLiveStrategy.CatalogId,
                new Dictionary<string, string> { ["symbols"] = "AAPL", ["quantity"] = "2" }) with
            {
                Budget = new ExecutionSdk.StrategyRunBudget(1_000m, 100m)
            };
            run = run with { InputHashSha256 = StrategyRunEntry.ComputeBoundInputHash(run) };
            await repository.RecordRunAsync(run);

            await using (var unable = CreateEngine(repository, hub, cache, orders))
                (await unable.TryLaunchAsync(run)).Reason.Should().Contain("cannot enforce the run's budget");

            var budgets = new StrategyRunBudgetRegistry();
            await using var engine = CreateEngine(repository, hub, cache, orders, runBudgets: budgets);
            var retained = (await repository.GetRunByIdAsync(run.RunId))!;
            retained.Budget.Should().Be(run.Budget);
            var launch = await engine.TryLaunchAsync(retained);
            launch.Launched.Should().BeTrue(launch.Reason);
            await PublishTradesUntilAsync(hub, cache, "AAPL", 100m, () => budgets.Read(run.RunId)?.Holdings.Count > 0);

            var usage = budgets.Read(run.RunId)!;
            usage.Unavailable.Should().BeNull();
            usage.Holdings["AAPL"].Quantity.Should().Be(2m);
            (usage.NetCash, usage.TradedNotional).Should().Be((-200m, 200m));

            (await engine.StopRunAsync(run.RunId)).Should().BeTrue();
            budgets.Read(run.RunId)!.Holdings["AAPL"].Quantity.Should().Be(2m, "an order it left behind can still be amended");

            // A budgeted run that could not start is known, but nothing shows what it used.
            var waiting = CreatePaperRun("no-such-strategy", new Dictionary<string, string> { ["symbols"] = "AAPL" }) with { Budget = run.Budget };
            waiting = waiting with { InputHashSha256 = StrategyRunEntry.ComputeBoundInputHash(waiting) };
            await repository.RecordRunAsync(waiting);
            (await engine.TryLaunchAsync(waiting)).Launched.Should().BeFalse();
            budgets.Read(waiting.RunId)!.Should().Match<ExecutionSdk.StrategyRunBudgetUsage>(idle => idle.Unavailable != null && !idle.HoldingsKnown);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RunBudget_IsPartOfTheRunsInputHash()
    {
        var run = StrategyRunEntry.Start("s", "S", RunType.Paper).WithStrategyArtifact("sa1-" + new string('a', 64));
        var hashes = new[]
        {
            run,
            run with { Budget = new(1_000m, 100m) },
            run with { Budget = new(1_000m, 101m) },
            run with { Budget = new(1_000m, 100m, 5_000m) }
        }.Select(StrategyRunEntry.ComputeBoundInputHash).ToArray();

        hashes.Should().OnlyHaveUniqueItems();
        hashes[0].Should().Be(run.InputHashSha256, "a run without a budget keeps the hash it had");
    }
}
