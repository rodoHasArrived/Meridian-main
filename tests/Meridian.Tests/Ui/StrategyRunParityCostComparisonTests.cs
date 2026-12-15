using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Execution.Services;
using Meridian.Strategies.Models;
using Meridian.Strategies.Storage;
using Meridian.Ui.Shared.Services;
using Xunit;
using ExecutionSdk = Meridian.Execution.Sdk;

namespace Meridian.Tests.Ui;

/// <summary>
/// The run comparison sets the flat slippage the research assumed beside what the run's retained
/// orders cost against the prices its strategy was acting on. Expected figures are worked by hand
/// in the comments. The comparison is evidence only and never changes the report's parity status.
/// </summary>
public sealed class StrategyRunParityCostComparisonTests
{
    private const string Scope = "paper";
    private static readonly Guid Account = Guid.Parse("8c6b0029-9422-4961-ad61-a0ab6cbb242d");
    private static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-11-10T15:00:00Z");
    private static string Root() => Path.Combine(Path.GetTempPath(), "Meridian.Tests", "parity-cost", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ObservedCostAboveTheParentBacktestsAssumption_IsAWarningWithTheDifference()
    {
        var (store, paper, backtest) = await RunsAsync(assumedSlippageBasisPoints: 20m);
        await using var journal = new ExecutionJournal(Root());
        // Decided 100.00, dispatch quote 100.20, filled 100.50 on 10 shares:
        // 5.00 against the decision on 1,000, or 50 bp. Dispatch to fill alone is 3.00 on 1,002: 29.94 bp.
        await OrderAsync(journal, "o1", paper.RunId, quantity: 10m, decision: 100.00m, quote: 100.20m, fill: 100.50m);

        var report = await new StrategyRunParityService(store).GetAsync(Account, paper.RunId, journal: journal, journalScope: Scope);

        report!.Cost.Should().Be(new StrategyRunCostComparison(
            backtest.RunId, "parent-run", 20m, 0m, FilledOrders: 1, MeasuredOrders: 1, DispatchToFillBasisPoints: 29.94m,
            DecisionMeasuredOrders: 1, FromDecisionBasisPoints: 50m, FromDecisionLessAssumedBasisPoints: 30m,
            StrategyRunCostComparisonStatus.AboveAssumption, ExplicitSlippageIncluded: false));
        var check = report.Checks.Single(item => item.Code == "COST_ASSUMPTION");
        check.Status.Should().Be("warning");
        check.Message.Should().Contain("the parent run give 20 bp of slippage").And.Contain("cost 50 bp, 30 bp above the assumption")
            .And.Contain("so none is added to the observed figure").And.Contain("Commissions and fees are in neither figure");
    }

    [Fact]
    public async Task ObservedCostBelowTheAssumption_PassesAndLeavesParityStatusAlone()
    {
        var (store, paper, _) = await RunsAsync(assumedSlippageBasisPoints: 20m, marketImpactCoefficient: 0.1m);
        await using var journal = new ExecutionJournal(Root());
        // Decided 100.00, quote 100.05, filled 100.10 on 10 shares: 1.00 on 1,000, or 10 bp.
        await OrderAsync(journal, "o1", paper.RunId, quantity: 10m, decision: 100.00m, quote: 100.05m, fill: 100.10m);

        var service = new StrategyRunParityService(store);
        var report = await service.GetAsync(Account, paper.RunId, journal: journal, journalScope: Scope);
        var withoutJournal = await service.GetAsync(Account, paper.RunId);

        report!.Cost!.Status.Should().Be(StrategyRunCostComparisonStatus.WithinAssumption);
        report.Cost.FromDecisionLessAssumedBasisPoints.Should().Be(-10m);
        var check = report.Checks.Single(item => item.Code == "COST_ASSUMPTION");
        check.Status.Should().Be("passed");
        check.Message.Should().Contain("10 bp below the assumption")
            .And.Contain("size-dependent impact, which this flat figure leaves out");
        report.Cost.AssumedMarketImpactCoefficient.Should().Be(0.1m);
        // The cost comparison adds evidence. It does not alter the parity verdict or the other checks.
        report.Status.Should().Be(withoutJournal!.Status);
        report.Checks.Where(item => item.Code != "COST_ASSUMPTION").Should().BeEquivalentTo(withoutJournal.Checks);
        withoutJournal.Cost.Should().BeNull();
    }

    [Fact]
    public async Task SlippageChargedAsSeparateCash_IsAddedSoAPaperRunCannotPassOnFillPricesAlone()
    {
        var (store, paper, _) = await RunsAsync(assumedSlippageBasisPoints: 20m);
        await using var journal = new ExecutionJournal(Root());
        // The paper engine fills at the quote and charges slippage as cash. Decided 100.00, quote and
        // fill 100.10 on 10 shares: 1.00 in price (10 bp), which alone is inside a 20 bp assumption.
        // With the 2.50 charge the run paid 3.50 on 1,000: 35 bp, 15 bp above it.
        await OrderAsync(journal, "o1", paper.RunId, quantity: 10m, decision: 100.00m, quote: 100.10m, fill: 100.10m, slippageCharge: 2.50m);

        var report = await new StrategyRunParityService(store).GetAsync(Account, paper.RunId, journal: journal, journalScope: Scope);

        report!.Cost.Should().BeEquivalentTo(new
        {
            FromDecisionBasisPoints = 35m,
            FromDecisionLessAssumedBasisPoints = 15m,
            ExplicitSlippageIncluded = true,
            Status = StrategyRunCostComparisonStatus.AboveAssumption
        });
        var check = report.Checks.Single(item => item.Code == "COST_ASSUMPTION");
        check.Status.Should().Be("warning");
        check.Message.Should().Contain("includes slippage charged as separate cash");
    }

    [Fact]
    public async Task OrdersWithoutDecisionPrices_AreNotComparedAndAnotherRunsOrdersAreIgnored()
    {
        var (store, paper, _) = await RunsAsync(assumedSlippageBasisPoints: 5m);
        await using var journal = new ExecutionJournal(Root());
        // Measured at dispatch (0.30 x 10 = 3.00 on 1,002: 29.94 bp) with no decision price.
        await OrderAsync(journal, "o1", paper.RunId, quantity: 10m, decision: null, quote: 100.20m, fill: 100.50m);
        // A costly order from a different run must not reach this run's comparison.
        await OrderAsync(journal, "other", "another-run", quantity: 10m, decision: 100m, quote: 110m, fill: 120m, seconds: 10);

        var report = await new StrategyRunParityService(store).GetAsync(Account, paper.RunId, journal: journal, journalScope: Scope);

        report!.Cost.Should().BeEquivalentTo(new
        {
            FilledOrders = 1,
            MeasuredOrders = 1,
            DispatchToFillBasisPoints = 29.94m,
            DecisionMeasuredOrders = 0,
            FromDecisionBasisPoints = (decimal?)null,
            FromDecisionLessAssumedBasisPoints = (decimal?)null,
            Status = StrategyRunCostComparisonStatus.NoObservedCost
        });
        var check = report.Checks.Single(item => item.Code == "COST_ASSUMPTION");
        check.Status.Should().Be("unassessed", "dispatch-to-fill cost leaves out the move from decision and is not compared");
        check.Message.Should().Contain("None of the run's 1 filled orders is measured from a decision price");
    }

    [Fact]
    public async Task RunWithoutRetainedExecutionAssumptions_IsUnassessedAndReadsNoCost()
    {
        var store = new StrategyRunStore();
        var paper = StrategyRunEntry.Start("trend", "Trend", RunType.Paper) with { FundAccountId = Account };
        await store.RecordRunAsync(paper);
        await using var journal = new ExecutionJournal(Root());
        await OrderAsync(journal, "o1", paper.RunId, quantity: 10m, decision: 100.00m, quote: 100.20m, fill: 100.50m);

        var report = await new StrategyRunParityService(store).GetAsync(Account, paper.RunId, journal: journal, journalScope: Scope);

        report!.Cost.Should().BeNull("a missing assumption is not an assumption of zero");
        report.Checks.Single(item => item.Code == "COST_ASSUMPTION").Status.Should().Be("unassessed");
    }

    private static async Task<(StrategyRunStore Store, StrategyRunEntry Paper, StrategyRunEntry Backtest)> RunsAsync(
        decimal assumedSlippageBasisPoints, decimal marketImpactCoefficient = 0m)
    {
        var realism = new BacktestRequest(new DateOnly(2026, 1, 1), new DateOnly(2026, 6, 30), Symbols: ["SPY"],
            SlippageBasisPoints: assumedSlippageBasisPoints, MarketImpactCoefficient: marketImpactCoefficient).ToRealismDescriptor();
        var backtest = StrategyRunEntry.Start("trend", "Trend", RunType.Backtest) with { FundAccountId = Account, ExecutionRealism = realism };
        var paper = StrategyRunEntry.Start("trend", "Trend", RunType.Paper) with { FundAccountId = Account, ParentRunId = backtest.RunId };
        var store = new StrategyRunStore();
        await store.RecordRunAsync(backtest);
        await store.RecordRunAsync(paper);
        return (store, paper, backtest);
    }

    private static async Task OrderAsync(ExecutionJournal journal, string id, string runId, decimal quantity,
        decimal? decision, decimal quote, decimal fill, int seconds = 0, decimal? slippageCharge = null)
    {
        await journal.AppendAsync(new(1, $"dispatch:{id}", Scope, Account, id, "Dispatch", At.AddSeconds(seconds),
            Request: new()
            {
                ClientOrderId = id,
                FundAccountId = Account,
                Symbol = "SPY",
                Side = ExecutionSdk.OrderSide.Buy,
                Type = ExecutionSdk.OrderType.Market,
                Quantity = quantity,
                StrategyId = "trend",
                Metadata = new Dictionary<string, string> { ["runId"] = runId },
                DecisionReference = decision is { } price
                    ? new(price, At.AddSeconds(seconds - 4), ExecutionSdk.OrderDecisionReferenceSources.Trade) : null
            },
            Reference: new(quote, At.AddSeconds(seconds), "test quote"),
            ReportingAssetClass: "USD_US_EQUITY"));
        await journal.AppendAsync(new(1, $"fill:{id}", Scope, Account, id, "Fill", At.AddSeconds(seconds + 1), Report: new()
        {
            OrderId = id,
            Symbol = "SPY",
            Side = ExecutionSdk.OrderSide.Buy,
            FilledQuantity = quantity,
            FillPrice = fill,
            Commission = 0m,
            Fees = 0m,
            SlippageCost = slippageCharge,
            OrderStatus = ExecutionSdk.OrderStatus.Filled,
            ReportType = ExecutionSdk.ExecutionReportType.Fill,
            Timestamp = At.AddSeconds(seconds + 1)
        }));
    }
}
