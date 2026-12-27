using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.FSharp;
using Meridian.FSharp.Promotion;
using Meridian.Strategies.Live;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Serialization;
using MeridianLedger = Meridian.Ledger.Ledger;

namespace Meridian.Tests.Strategies;

/// <summary>
/// Unit contract tests for <see cref="LiveRunMetricsTracker"/>.
///
/// <para>
/// Regression guard: this tracker and <c>BacktestMetricsEngine</c> both populate the same
/// <see cref="BacktestMetrics"/> record, so they must agree on units. The tracker previously
/// wrote <c>MaxDrawdownPercent</c> in percent units (15.0) while the metrics engine wrote a
/// fraction (0.15). Because the workstation multiplies by 100 at render time, live and paper
/// runs displayed drawdown 100x too large.
/// </para>
/// </summary>
public sealed class LiveRunMetricsTrackerTests
{
    private static readonly DateTimeOffset StartedAt = new(2024, 1, 2, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Build_ExplicitRunAttributedFinancing_AdjustsGrossProfitAndInterestMetric()
    {
        var ledger = new MeridianLedger();
        ledger.PostLines(StartedAt.AddHours(2), "Assessed financing",
        [
            (Meridian.Ledger.LedgerAccounts.MarginInterestExpenseFor("account-1"), 12.50m, 0m),
            (Meridian.Ledger.LedgerAccounts.CashAccount("account-1"), 0m, 12.50m)
        ]);
        ledger.PostLines(StartedAt.AddDays(-1), "Earlier period",
        [
            (Meridian.Ledger.LedgerAccounts.MarginInterestExpense, 100m, 0m),
            (Meridian.Ledger.LedgerAccounts.Cash, 0m, 100m)
        ]);
        var result = new LiveRunMetricsTracker(1_000m, StartedAt).Build("BrokerPaper",
            new HashSet<string>(), 987.50m, ledger, StartedAt.AddDays(1), runAttributedMarginInterest: 12.50m);
        result.Metrics.TotalMarginInterest.Should().Be(12.50m);
        result.Metrics.NetPnl.Should().Be(-12.50m);
        result.Metrics.GrossPnl.Should().Be(0m);
        result.EngineMetadata!.FinancingCoverageStatus.Should().Be(BacktestFinancingCoverageStatuses.Available);
        result.EngineMetadata.RunAttributedMarginInterest.Should().Be(12.50m);
    }

    [Fact]
    public void Build_AccountExpenseLedgerWithoutRunAllocation_RemainsUnavailable()
    {
        var accountLedger = new MeridianLedger();
        accountLedger.PostLines(StartedAt.AddHours(1), "Account financing",
        [
            (Meridian.Ledger.LedgerAccounts.MarginInterestExpense, 12.50m, 0m),
            (Meridian.Ledger.LedgerAccounts.Cash, 0m, 12.50m)
        ]);
        var result = new LiveRunMetricsTracker(1_000m, StartedAt).Build("BrokerPaper",
            new HashSet<string>(), 987.50m, accountLedger, StartedAt.AddDays(1));
        result.EngineMetadata!.FinancingCoverageStatus.Should().Be(BacktestFinancingCoverageStatuses.Unavailable);
        result.EngineMetadata.RunAttributedMarginInterest.Should().BeNull();
        result.EngineMetadata.CoverageWarnings.Should().Contain(LiveRunMetricsTracker.FinancingUnavailableWarning);
        result.Metrics.TotalMarginInterest.Should().Be(0m, "the legacy decimal is only a compatibility placeholder");
        result.Metrics.GrossPnl.Should().Be(-12.50m, "unknown account costs cannot be allocated to a run by inspecting its ledger");
    }

    [Fact]
    public void Build_ExplicitMeasuredZero_IsAvailableAndDistinctFromUnavailable()
    {
        var result = new LiveRunMetricsTracker(1_000m, StartedAt).Build("BrokerPaper",
            new HashSet<string>(), 1_000m, new MeridianLedger(), StartedAt.AddDays(1), runAttributedMarginInterest: 0m);
        result.EngineMetadata!.FinancingCoverageStatus.Should().Be(BacktestFinancingCoverageStatuses.Available);
        result.EngineMetadata.RunAttributedMarginInterest.Should().Be(0m);
        result.EngineMetadata.CoverageWarnings.Should().NotContain(LiveRunMetricsTracker.FinancingUnavailableWarning);
    }

    [Fact]
    public void Build_WithoutClosedTradeAccounting_ReportsOutcomeMetricsAsUnavailable()
    {
        var tracker = new LiveRunMetricsTracker(1_000m, StartedAt);
        tracker.RecordFill(CreateFill("SPY", 1, 100m), StartedAt);
        var result = tracker.Build("BrokerPaper", new HashSet<string>(), 1_000m,
            new MeridianLedger(), StartedAt.AddDays(1));

        double.IsNaN(result.Metrics.WinRate).Should().BeTrue();
        double.IsNaN(result.Metrics.ProfitFactor).Should().BeTrue();
        result.Metrics.TotalTrades.Should().Be(0, "fills do not establish completed trade outcomes");
        result.EngineMetadata!.CoverageWarnings.Should().NotBeEmpty();
        var json = JsonSerializer.SerializeToElement(result.Metrics);
        json.GetProperty(nameof(BacktestMetrics.WinRate)).ValueKind.Should().Be(JsonValueKind.Null);
        json.GetProperty(nameof(BacktestMetrics.ProfitFactor)).ValueKind.Should().Be(JsonValueKind.Null);
        var restored = json.Deserialize<BacktestMetrics>()!;
        double.IsNaN(restored.WinRate).Should().BeTrue();
        double.IsNaN(restored.ProfitFactor).Should().BeTrue();

        var retained = JsonSerializer.SerializeToElement(result, StrategyRunPersistenceJson.Options);
        retained.GetProperty("metrics").GetProperty("winRate").ValueKind.Should().Be(JsonValueKind.Null);
        retained.GetProperty("metrics").GetProperty("profitFactor").ValueKind.Should().Be(JsonValueKind.Null);
        var restoredRun = retained.Deserialize<BacktestResult>(StrategyRunPersistenceJson.Options)!;
        double.IsNaN(restoredRun.Metrics.WinRate).Should().BeTrue();
        double.IsNaN(restoredRun.Metrics.ProfitFactor).Should().BeTrue();
    }

    [Fact]
    public void Build_LargerLaterCurrencyLoss_PreservesWorstPercentageAndBlocksPromotion()
    {
        var metrics = BuildMetricsFor([100m, 50m, 1_000m, 900m], initialEquity: 100m, finalEquity: 900m);

        metrics.MaxDrawdown.Should().Be(100m);
        metrics.MaxDrawdownPercent.Should().Be(0.5m);
        metrics.CalmarRatio.Should().Be((double)(metrics.AnnualizedReturn / 0.5m));

        var result = new LiveRunMetricsTracker(100m, StartedAt).Build(
            "BrokerPaper", new HashSet<string>(), 900m, new MeridianLedger(), StartedAt.AddDays(4));
        result = result with { Metrics = metrics };
        var criteria = new PromotionCriteria(0.0, 0.25m, 0m);
        // A policy input with a non-live target and no walk-forward evidence, so the live-only
        // and out-of-sample rules are skipped and only the Sharpe, drawdown and total-return
        // thresholds can fail. The drawdown rule under test does not depend on the target.
        var decision = Interop.PromotionInterop.EvaluatePromotionPolicy(new PromotionPolicy.PromotionPolicyInput(
            isRunCompleted: true,
            hasMetrics: true,
            sharpeRatio: result.Metrics.SharpeRatio,
            maxDrawdownPercent: result.Metrics.MaxDrawdownPercent,
            totalReturn: result.Metrics.TotalReturn,
            minSharpeRatio: criteria.MinSharpeRatio,
            maxAllowedDrawdownPercent: criteria.MaxAllowedDrawdownPercent,
            minTotalReturn: criteria.MinTotalReturn,
            isLiveTarget: false,
            hasCompleteTrustEvidence: true,
            hasFreshTrustEvidence: true,
            isLiveExecutionEnabled: true,
            isCircuitBreakerOpen: false,
            hasConflictingOverride: false,
            hasActiveLivePromotionOverride: true,
            requiredManualOverrideKind: string.Empty,
            requireWalkForwardEvidence: false,
            hasWalkForwardEvidence: false,
            outOfSampleSharpeRatio: 0.0,
            walkForwardDegradationRatio: 0.0,
            minOutOfSampleSharpe: 0.0,
            minWalkForwardDegradationRatio: 0.0,
            outOfSampleMaxDrawdownPercent: 0m,
            maxOutOfSampleDrawdownPercent: 1m));
        decision.Eligible.Should().BeFalse(
            "the 50% historical loss must reject promotion even after a later higher-dollar 10% decline");
        decision.Reasons.Should().ContainSingle(reason => reason.Contains("Max drawdown", StringComparison.Ordinal));
    }

    /// <summary>
    /// Equity 1,000 -> 1,100 (peak) -> 950 (trough) -> 1,050.
    /// Worst drawdown is 1,100 -> 950 = 150, i.e. 150/1100 ≈ 0.13636 as a fraction of peak.
    /// </summary>
    [Fact]
    public void Build_MaxDrawdownPercent_IsAFractionOfPeakEquityNotPercentUnits()
    {
        var metrics = BuildMetricsFor([1_100m, 950m, 1_050m], initialEquity: 1_000m, finalEquity: 1_050m);

        metrics.MaxDrawdown.Should().Be(150m, "the worst peak-to-trough decline is 1100 - 950");

        metrics.MaxDrawdownPercent.Should().BeApproximately(150m / 1_100m, 1e-10m,
            "MaxDrawdownPercent is a FRACTION of peak equity (~0.1364), matching BacktestMetricsEngine; " +
            "emitting percent units (13.64) here renders as a 1364% drawdown in the workstation");

        metrics.MaxDrawdownPercent.Should().BeLessThan(1m,
            "a drawdown that never exceeded 100% of peak equity must stay below 1.0 in fraction units");
    }

    /// <summary>
    /// Calmar is annualized return divided by max drawdown. Both operands must be in the same
    /// units; the tracker previously compensated for its percent-unit drawdown by dividing by
    /// 100 here, so changing the drawdown unit without changing this would break Calmar.
    /// </summary>
    [Fact]
    public void Build_CalmarRatio_DividesAnnualizedReturnByTheSameFractionItReports()
    {
        var metrics = BuildMetricsFor([1_100m, 950m, 1_050m], initialEquity: 1_000m, finalEquity: 1_050m);

        var expectedCalmar = (double)(metrics.AnnualizedReturn / metrics.MaxDrawdownPercent);

        metrics.CalmarRatio.Should().BeApproximately(expectedCalmar, 1e-9,
            "Calmar must be derived from the same drawdown fraction the tracker reports");
    }

    /// <summary>
    /// Live and backtest runs emit the same <see cref="BacktestMetrics"/> record, so the tracker uses
    /// the BacktestMetricsEngine formulas: geometric annualisation over calendar days, sample standard
    /// deviation for Sharpe, and downside deviation over losing days only for Sortino.
    /// </summary>
    [Fact]
    public void Build_RatioFormulas_MatchTheBacktestMetricsEngine()
    {
        var metrics = BuildMetricsFor([1_100m, 950m, 1_050m], initialEquity: 1_000m, finalEquity: 1_050m);

        double[] returns = [0.1, (950.0 - 1_100.0) / 1_100.0, (1_050.0 - 950.0) / 950.0];
        var mean = returns.Average();
        var sampleStd = Math.Sqrt(returns.Sum(r => (r - mean) * (r - mean)) / (returns.Length - 1));
        var downside = returns.Where(r => r < 0).ToArray();
        var downsideDev = Math.Sqrt(downside.Average(r => r * r));
        var years = 3.0 / 365.0; // session start to end: the first snapshot already carries a day

        metrics.SharpeRatio.Should().BeApproximately(mean / sampleStd * Math.Sqrt(252.0), 1e-9);
        metrics.SortinoRatio.Should().BeApproximately(mean / downsideDev * Math.Sqrt(252.0), 1e-9);
        ((double)metrics.AnnualizedReturn).Should().BeApproximately(Math.Pow(1.05, 1.0 / years) - 1.0, 1e-6);
    }

    [Fact]
    public void Build_TotalLoss_ReportsMinusOneAnnualisedReturnAndFiniteRatios()
    {
        var metrics = BuildMetricsFor([500m, 0m], initialEquity: 1_000m, finalEquity: 0m);

        metrics.AnnualizedReturn.Should().Be(-1m);
        double.IsFinite(metrics.SharpeRatio).Should().BeTrue();
        double.IsFinite(metrics.SortinoRatio).Should().BeTrue();
    }

    [Fact]
    public void Build_WhenEquityOnlyRises_ReportsZeroDrawdownAndZeroCalmar()
    {
        var metrics = BuildMetricsFor([1_050m, 1_100m, 1_200m], initialEquity: 1_000m, finalEquity: 1_200m);

        metrics.MaxDrawdown.Should().Be(0m);
        metrics.MaxDrawdownPercent.Should().Be(0m);
        metrics.CalmarRatio.Should().Be(0, "Calmar is undefined without a drawdown and is reported as zero");
    }

    /// <summary>
    /// Regression guard for the fixed-income booking convention carried by
    /// <c>TradeExecutedEvent.GrossValue</c> and the OMS fill stamp: a face-value fill quotes its
    /// price as a percentage of par, so 100,000 face at 101.25 is a $101,250 cash movement.
    /// The tracker previously multiplied quantity by the raw price and booked $10,125,000.
    /// </summary>
    [Fact]
    public void RecordFill_FaceValuePercentOfParFill_BooksTheParScaledCashFlow()
    {
        var tracker = new LiveRunMetricsTracker(initialEquity: 1_000_000m, StartedAt);

        tracker.RecordFill(
            CreateFill(symbol: "US912828XG55", quantity: 100_000, price: 101.25m),
            StartedAt,
            usesFaceValuePercentageOfPar: true);

        var cashFlow = BuildCashFlows(tracker).Should().ContainSingle().Subject;
        cashFlow.Amount.Should().Be(-101_250m,
            "a buy of 100,000 face at a clean price of 101.25 percent of par spends $101,250, not $10,125,000");
        cashFlow.Quantity.Should().Be(100_000);
        cashFlow.Price.Should().Be(101.25m, "the cash flow still reports the price as it was quoted");
    }

    [Fact]
    public void RecordFill_FaceValueSell_BooksParScaledProceeds()
    {
        var tracker = new LiveRunMetricsTracker(initialEquity: 1_000_000m, StartedAt);

        // Sells carry a negative signed quantity, so the proceeds come back positive.
        tracker.RecordFill(
            CreateFill(symbol: "US912828XG55", quantity: -100_000, price: 99.50m),
            StartedAt,
            usesFaceValuePercentageOfPar: true);

        BuildCashFlows(tracker).Should().ContainSingle()
            .Which.Amount.Should().Be(99_500m, "selling 100,000 face at 99.50 percent of par raises $99,500");
    }

    [Fact]
    public void RecordFill_MultipliedContract_BooksTheSameCashTheBookMoved()
    {
        // The paper portfolio debits 1 contract × $2.50 × 100 = $250; the run's retained cash-flow
        // history must reconcile with it rather than record a $2.50 outflow.
        var tracker = new LiveRunMetricsTracker(initialEquity: 10_000m, StartedAt);

        tracker.RecordFill(
            CreateFill(symbol: "AAPL261218C00250000", quantity: 1, price: 2.50m),
            StartedAt,
            usesFaceValuePercentageOfPar: false,
            contractMultiplier: 100m);

        BuildCashFlows(tracker).Should().ContainSingle()
            .Which.Amount.Should().Be(-250m);
    }

    [Fact]
    public void RecordFill_EquityFill_StillBooksRawQuantityTimesPrice()
    {
        var tracker = new LiveRunMetricsTracker(initialEquity: 1_000_000m, StartedAt);

        tracker.RecordFill(CreateFill(symbol: "AAPL", quantity: 100, price: 50.25m), StartedAt);

        BuildCashFlows(tracker).Should().ContainSingle()
            .Which.Amount.Should().Be(-5_025m, "an outright equity fill books quantity times price unscaled");
    }

    private static FillEvent CreateFill(string symbol, long quantity, decimal price) => new(
        FillId: Guid.NewGuid(),
        OrderId: Guid.NewGuid(),
        Symbol: symbol,
        FilledQuantity: quantity,
        FillPrice: price,
        Commission: 0m,
        FilledAt: StartedAt);

    [Fact]
    public void RecordDayEnd_ReportsLongAndShortExposureFromAccounts_NotEquityMinusCash()
    {
        // Long $100k and short $60k with $1,000k cash: equity 1,040k. Equity minus cash nets the
        // book to $40k long and no short; the accounts carry the real split (gross $160k).
        var tracker = new LiveRunMetricsTracker(1_000_000m, StartedAt);
        var account = new FinancialAccountSnapshot(
            AccountId: "live",
            DisplayName: "Live",
            Kind: FinancialAccountKind.Brokerage,
            Institution: "Paper",
            Cash: 1_000_000m,
            MarginBalance: 0m,
            LongMarketValue: 100_000m,
            ShortMarketValue: -60_000m,
            Equity: 1_040_000m,
            Positions: new Dictionary<string, Position>(),
            Rules: new FinancialAccountRules());

        tracker.RecordDayEnd(
            DateOnly.FromDateTime(StartedAt.UtcDateTime).AddDays(1),
            cash: 1_000_000m,
            equity: 1_040_000m,
            positions: new Dictionary<string, Position>(),
            accounts: new Dictionary<string, FinancialAccountSnapshot> { ["live"] = account });
        var snapshot = tracker.Build("BrokerPaper", new HashSet<string>(), 1_040_000m, new MeridianLedger(), StartedAt.AddDays(1))
            .Snapshots.Single();

        snapshot.LongMarketValue.Should().Be(100_000m);
        snapshot.ShortMarketValue.Should().Be(-60_000m);
        (snapshot.LongMarketValue + Math.Abs(snapshot.ShortMarketValue)).Should().Be(160_000m, "gross exposure");
    }

    [Fact]
    public void RecordDayEnd_WithoutAccounts_KeepsTheNetFallback()
    {
        var tracker = new LiveRunMetricsTracker(1_000m, StartedAt);

        tracker.RecordDayEnd(
            DateOnly.FromDateTime(StartedAt.UtcDateTime).AddDays(1),
            cash: 600m,
            equity: 1_000m,
            positions: new Dictionary<string, Position>(),
            accounts: new Dictionary<string, FinancialAccountSnapshot>());
        var snapshot = tracker.Build("BrokerPaper", new HashSet<string>(), 1_000m, new MeridianLedger(), StartedAt.AddDays(1))
            .Snapshots.Single();

        snapshot.LongMarketValue.Should().Be(400m);
        snapshot.ShortMarketValue.Should().Be(0m);
    }

    [Fact]
    public void Recovery_days_follow_the_worst_fractional_drawdown_and_its_first_recovery()
    {
        var recovered = BuildMetricsFor([80m, 90m, 100m, 200m, 170m], 100m, 170m);
        recovered.MaxDrawdown.Should().Be(30m);
        recovered.MaxDrawdownPercent.Should().Be(0.2m);
        recovered.MaxDrawdownRecoveryDays.Should().Be(2);
        BuildMetricsFor([80m, 100m, 70m], 100m, 70m).MaxDrawdownRecoveryDays.Should().Be(0);
    }

    private static IReadOnlyList<TradeCashFlow> BuildCashFlows(LiveRunMetricsTracker tracker) => tracker
        .Build(
            engineId: "BrokerPaper",
            universe: new HashSet<string>(),
            finalEquity: 1_000_000m,
            ledger: new MeridianLedger(),
            endedAt: StartedAt.AddDays(1))
        .CashFlows
        .OfType<TradeCashFlow>()
        .ToArray();

    private static BacktestMetrics BuildMetricsFor(
        IReadOnlyList<decimal> dailyEquity,
        decimal initialEquity,
        decimal finalEquity)
    {
        var tracker = new LiveRunMetricsTracker(initialEquity, StartedAt);
        var date = DateOnly.FromDateTime(StartedAt.UtcDateTime);

        for (var i = 0; i < dailyEquity.Count; i++)
        {
            tracker.RecordDayEnd(
                date.AddDays(i + 1),
                cash: dailyEquity[i],
                equity: dailyEquity[i],
                positions: new Dictionary<string, Position>(),
                accounts: new Dictionary<string, FinancialAccountSnapshot>());
        }

        var result = tracker.Build(
            engineId: "BrokerPaper",
            universe: new HashSet<string>(),
            finalEquity: finalEquity,
            ledger: new MeridianLedger(),
            endedAt: StartedAt.AddDays(dailyEquity.Count));

        return result.Metrics;
    }
}
