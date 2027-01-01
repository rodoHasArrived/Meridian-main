using FluentAssertions;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Xunit;

namespace Meridian.Tests.Execution;

public sealed class SessionTcaReporterTests
{
    private static ExecutionReport MakeFill(
        string symbol,
        OrderSide side,
        decimal quantity,
        decimal price,
        decimal? commission = null,
        string? orderId = null,
        DateTimeOffset? timestamp = null,
        ExecutionReportType reportType = ExecutionReportType.Fill,
        decimal? orderQuantity = null) => new()
        {
            OrderId = orderId ?? $"order-{Guid.NewGuid():N}",
            ReportType = reportType,
            Symbol = symbol,
            Side = side,
            OrderStatus = OrderStatus.Filled,
            OrderQuantity = orderQuantity ?? quantity,
            FilledQuantity = quantity,
            FillPrice = price,
            Commission = commission,
            Timestamp = timestamp ?? DateTimeOffset.UtcNow
        };

    private static OrderState MakeOrder(
        string orderId,
        string symbol,
        OrderSide side,
        decimal quantity,
        decimal? limitPrice = null,
        DateTimeOffset? createdAt = null) => new()
        {
            OrderId = orderId,
            Symbol = symbol,
            Side = side,
            Type = limitPrice.HasValue ? OrderType.Limit : OrderType.Market,
            Quantity = quantity,
            FilledQuantity = quantity,
            LimitPrice = limitPrice,
            Status = OrderStatus.Filled,
            CreatedAt = createdAt ?? DateTimeOffset.UtcNow
        };

    [Fact]
    public void Generate_EmptyFills_ReturnsZeroedReport()
    {
        var report = SessionTcaReporter.Generate("session-1", "strategy-1", Array.Empty<ExecutionReport>());

        report.SessionId.Should().Be("session-1");
        report.StrategyId.Should().Be("strategy-1");
        report.CostSummary.TotalFills.Should().Be(0);
        report.CostSummary.TotalNotional.Should().Be(0m);
        report.CostSummary.CommissionRateBps.Should().Be(0.0);
        report.SymbolSummaries.Should().BeEmpty();
        report.Outliers.Should().BeEmpty();
        report.ExecutionQuality.Should().Be(SessionTcaExecutionQuality.Empty);
    }

    [Fact]
    public void Generate_IgnoresNonFillReportsAndFillsWithoutPrice()
    {
        var fills = new[]
        {
            MakeFill("SPY", OrderSide.Buy, 100m, 400m, commission: 1m),
            MakeFill("SPY", OrderSide.Buy, 100m, 400m, reportType: ExecutionReportType.Rejected),
            MakeFill("SPY", OrderSide.Buy, 100m, 400m, reportType: ExecutionReportType.Cancelled),
            MakeFill("SPY", OrderSide.Buy, 100m, 400m) with { FillPrice = null },
            MakeFill("SPY", OrderSide.Buy, 0m, 400m)
        };

        var report = SessionTcaReporter.Generate("s", "strat", fills);

        report.CostSummary.TotalFills.Should().Be(1);
        report.CostSummary.TotalBuyNotional.Should().Be(40_000m);
    }

    [Fact]
    public void Generate_ComputesSideSplitAndCommissionRate()
    {
        var fills = new[]
        {
            // Buy: 100 × 400 = 40,000 notional, $2 commission
            MakeFill("SPY", OrderSide.Buy, 100m, 400m, commission: 2m),
            // Sell: 50 × 402 = 20,100 notional, $1 commission
            MakeFill("SPY", OrderSide.Sell, 50m, 402m, commission: 1m)
        };

        var report = SessionTcaReporter.Generate("s", "strat", fills);

        report.CostSummary.TotalBuyNotional.Should().Be(40_000m);
        report.CostSummary.TotalSellNotional.Should().Be(20_100m);
        report.CostSummary.TotalNotional.Should().Be(60_100m);
        report.CostSummary.TotalCommissions.Should().Be(3m);
        report.CostSummary.BuyFills.Should().Be(1);
        report.CostSummary.SellFills.Should().Be(1);
        // 3 / 60,100 × 10,000 ≈ 0.499 bps
        report.CostSummary.CommissionRateBps.Should().BeApproximately(0.5, 0.01);
    }

    [Fact]
    public void Generate_FaceValueBond_UsesCleanPrincipalForCostsAndRetainsQuotedVwap()
    {
        var fill = MakeFill("BOND", OrderSide.Sell, 10_000m, 98.5m, commission: 9.85m)
            with
        { UsesFaceValuePercentageOfPar = true };

        var report = SessionTcaReporter.Generate("s", "strat", [fill]);

        report.CostSummary.TotalSellNotional.Should().Be(9_850m);
        report.CostSummary.CommissionRateBps.Should().Be(10);
        var symbol = report.SymbolSummaries.Should().ContainSingle().Subject;
        symbol.TotalSellNotional.Should().Be(9_850m);
        symbol.AvgSellPrice.Should().Be(98.5m);
    }

    [Fact]
    public void Generate_MultipliedContract_ReportsCommissionRateOnTheMultipliedPrincipal()
    {
        // One contract at $10 with multiplier 100 is $1,000 of principal; a $1 commission is
        // 10 bp of it, not the 1,000 bp an unmultiplied $10 notional would report.
        var fills = new[]
        {
            MakeFill("AAPL261218C00250000", OrderSide.Buy, 1m, 10m, commission: 1m) with { LotMultiplier = 100m }
        };

        var report = SessionTcaReporter.Generate("s", "strat", fills);

        report.CostSummary.TotalNotional.Should().Be(1_000m);
        report.CostSummary.CommissionRateBps.Should().BeApproximately(10.0, 0.01);
    }

    [Fact]
    public void Generate_ComputesPerSymbolVwapAndSortsByCommission()
    {
        var fills = new[]
        {
            MakeFill("AAPL", OrderSide.Buy, 100m, 200m, commission: 0.5m),
            MakeFill("AAPL", OrderSide.Buy, 300m, 210m, commission: 0.5m),
            MakeFill("MSFT", OrderSide.Sell, 10m, 500m, commission: 5m)
        };

        var report = SessionTcaReporter.Generate("s", "strat", fills);

        report.SymbolSummaries.Should().HaveCount(2);
        // MSFT first: higher total commission.
        report.SymbolSummaries[0].Symbol.Should().Be("MSFT");
        report.SymbolSummaries[0].AvgSellPrice.Should().Be(500m);

        var aapl = report.SymbolSummaries[1];
        aapl.Symbol.Should().Be("AAPL");
        // VWAP = (100×200 + 300×210) / 400 = 207.5
        aapl.AvgBuyPrice.Should().Be(207.5m);
        aapl.TotalBuyNotional.Should().Be(83_000m);
        aapl.TotalFills.Should().Be(2);
    }

    [Fact]
    public void Generate_MixedTape_PreservesQuotedPricesAndBothCommissionDenominators()
    {
        var start = new DateTimeOffset(2026, 12, 1, 14, 30, 0, TimeSpan.Zero);
        // The two buy reports arrive out of order. Cumulative 1 then 3 means 1 at $2
        // and 2 at $4. The 100x multiplier affects principal but not the quoted VWAP.
        var fills = new[]
        {
            MakeFill("OPT", OrderSide.Buy, 3m, 4m, null, "buy", start.AddSeconds(5))
                with { LotMultiplier = 100m, HasOrderTerms = true, OrderLimitPrice = 4m },
            MakeFill("BOND", OrderSide.Sell, 1_000m, 99m, 0m, "bond", start.AddSeconds(2))
                with { UsesFaceValuePercentageOfPar = true },
            MakeFill("OPT", OrderSide.Buy, 1m, 2m, 0.20m, "buy", start.AddSeconds(1), ExecutionReportType.PartialFill, 3m)
                with { LotMultiplier = 100m, HasOrderTerms = true, OrderLimitPrice = 2.5m },
            MakeFill("OPT", OrderSide.Sell, 0.5m, 6m, -0.03m, "sell", start.AddSeconds(3))
                with { LotMultiplier = 100m },
            MakeFill("bond", OrderSide.Sell, 10m, 100m, null, "other", start.AddSeconds(4))
                with { UsesFaceValuePercentageOfPar = true }
        };
        var orders = new[] { MakeOrder("buy", "OPT", OrderSide.Buy, 3m, createdAt: start) };

        var report = SessionTcaReporter.Generate("s", "strategy", fills, orders);

        // $0.17 over $2,300 total versus $200 + $300 + $990 with reported fees.
        report.CostSummary.Should().Be(new SessionTcaCostSummary(0.17m, 1_000m, 1_300m, 2_300m, 0.74, 5, 2, 3)
        {
            CommissionCoverage = new(3, 1_490m, 0.17m)
        });
        report.CostSummary.CommissionCoverage.ReportedRateBps.Should().Be(1.14m);
        report.SymbolSummaries.Should().HaveCount(3);
        report.SymbolSummaries[0].Should().Be(new SessionSymbolTcaSummary("OPT", 1_000m, 300m, 3.3333m, 6m, 0.17m, 1.31, 3)
        {
            CommissionCoverage = new(2, 500m, 0.17m)
        });
        report.SymbolSummaries.Single(s => s.Symbol == "BOND").CommissionCoverage.Should().Be(new SessionCommissionCoverage(1, 990m, 0m));
        report.SymbolSummaries.Single(s => s.Symbol == "bond").CommissionCoverage.ReportedRateBps.Should().BeNull();
        report.Outliers.Should().Equal(new SessionTcaFillOutlier("buy", "OPT", 200m, 0.20m, 10, start.AddSeconds(1)));
        // 2,000 bps improvement on $200 and none on $800. Median of 1 and 5 seconds.
        report.ExecutionQuality.Should().Be(new SessionTcaExecutionQuality(1, 400, 3, 2) { BenchmarkedFillCount = 2 });
    }

    [Fact]
    public void Generate_AccumulatesSignedCommissionsInTapeOrderAtEachLevel()
    {
        var start = new DateTimeOffset(2026, 12, 1, 14, 30, 0, TimeSpan.Zero);
        var report = SessionTcaReporter.Generate("s", "strategy",
        [
            MakeFill("A", OrderSide.Buy, 1m, 100m, 10m, "first", start),
            MakeFill("B", OrderSide.Buy, 1m, 100m, 1e-28m, "second", start.AddSeconds(1)),
            MakeFill("A", OrderSide.Sell, 1m, 100m, -10m, "third", start.AddSeconds(2))
        ]);

        // Decimal rounds 10 + 1e-28 to 10 before the rebate. Summing symbol totals
        // instead would cancel A first and incorrectly carry B's residue into the session.
        report.CostSummary.TotalCommissions.Should().Be(0m);
        report.CostSummary.CommissionCoverage.Should().Be(new SessionCommissionCoverage(3, 300m, 0m));
        report.SymbolSummaries[0].Symbol.Should().Be("B");
        report.SymbolSummaries[0].TotalCommission.Should().Be(1e-28m);
    }

    [Theory]
    [InlineData(6000, false)]
    [InlineData(6001, true)]
    public void Generate_ComparesUnroundedRateStrictlyAboveThreeTimesEvenSampleMedian(int milliBps, bool flagged)
    {
        // On $10,000 the fee in dollars equals the rate in bps. The median is (1 + 3) / 2.
        var start = new DateTimeOffset(2026, 12, 1, 14, 30, 0, TimeSpan.Zero);
        var fills = new[] { 0m, 1m, 3m, milliBps / 1_000m }
            .Select((fee, index) => MakeFill("A", OrderSide.Buy, 100m, 100m, fee, $"order-{index}", start.AddSeconds(index))).ToArray();

        var outliers = SessionTcaReporter.Generate("s", "strategy", fills).Outliers;

        if (flagged)
            outliers.Should().ContainSingle().Which.CommissionRateBps.Should().Be(6);
        else
            outliers.Should().BeEmpty();
    }

    [Fact]
    public void Generate_ParQuoteBelowDecimalPrecision_RetainsFeeWithoutInventingARate()
    {
        // The quote converts to a fraction of par before multiplication by face.
        // In decimal, 1e-28 / 100 rounds to zero whereas (100 * 1e-28) / 100 does not.
        var fill = MakeFill("BOND", OrderSide.Buy, 100m, 1e-28m, 1m, "bond",
            new DateTimeOffset(2026, 6, 1, 14, 30, 0, TimeSpan.Zero)) with
        {
            UsesFaceValuePercentageOfPar = true,
            LotMultiplier = 100m
        };

        var report = SessionTcaReporter.Generate("s", "strategy", [fill]);

        report.CostSummary.CommissionCoverage.Should().Be(new SessionCommissionCoverage(1, 0m, 1m));
        report.CostSummary.CommissionCoverage.ReportedRateBps.Should().BeNull();
        report.CostSummary.CommissionRateBps.Should().Be(0);
        report.SymbolSummaries.Should().ContainSingle().Which.CommissionCoverage.Should().Be(report.CostSummary.CommissionCoverage);
        report.Outliers.Should().BeEmpty();
    }

    [Fact]
    public void Generate_MalformedTape_ReportsSessionErrorsThenInvalidSymbolsBeforeQuotedWeights()
    {
        var start = new DateTimeOffset(2026, 12, 1, 14, 30, 0, TimeSpan.Zero);
        var missingSymbol = MakeFill(null!, OrderSide.Buy, 1m, 0.1m, decimal.MaxValue, "missing", start.AddSeconds(1));

        // The session commission rate overflows before the missing symbol is inspected.
        Assert.Throws<OverflowException>(() => SessionTcaReporter.Generate("s", "strategy", [missingSymbol]));

        // At 2% of par the principal fits, but the unscaled quoted price times face overflows.
        // A missing key anywhere in the tape is reported before symbol-specific arithmetic.
        var bond = MakeFill("BOND", OrderSide.Buy, decimal.MaxValue, 2m, 1m, "bond", start) with
        {
            UsesFaceValuePercentageOfPar = true
        };
        Assert.Throws<ArgumentNullException>(() =>
            SessionTcaReporter.Generate("s", "strategy", [bond, missingSymbol with { Commission = null }]));
    }

    [Fact]
    public void Generate_FlagsCommissionOutliersAboveMedianMultiple()
    {
        var fills = new[]
        {
            // Baseline fills at ~0.25 bps (1 / 40,000 × 10,000)
            MakeFill("SPY", OrderSide.Buy, 100m, 400m, commission: 1m),
            MakeFill("SPY", OrderSide.Buy, 100m, 400m, commission: 1m),
            MakeFill("SPY", OrderSide.Buy, 100m, 400m, commission: 1m),
            // Outlier at 25 bps (100 / 40,000 × 10,000) — > 3× median and > 1 bps floor.
            MakeFill("SPY", OrderSide.Buy, 100m, 400m, commission: 100m, orderId: "outlier-order")
        };

        var report = SessionTcaReporter.Generate("s", "strat", fills);

        report.Outliers.Should().ContainSingle();
        report.Outliers[0].OrderId.Should().Be("outlier-order");
        report.Outliers[0].CommissionRateBps.Should().BeApproximately(25.0, 0.01);
    }

    [Fact]
    public void Generate_DoesNotFlagOutliersBelowMinimumRateFloor()
    {
        var fills = new[]
        {
            // All commissions well below the 1 bps outlier floor.
            MakeFill("SPY", OrderSide.Buy, 100m, 400m, commission: 0.001m),
            MakeFill("SPY", OrderSide.Buy, 100m, 400m, commission: 0.001m),
            MakeFill("SPY", OrderSide.Buy, 100m, 400m, commission: 0.03m)
        };

        var report = SessionTcaReporter.Generate("s", "strat", fills);

        report.Outliers.Should().BeEmpty();
    }

    [Fact]
    public void Generate_SeparatesReportedRebatesAndZeroFeesFromMissingCommission()
    {
        var report = SessionTcaReporter.Generate("s", "strategy",
        [
            MakeFill("BOND", OrderSide.Buy, 1000m, 100m, -1m) with { UsesFaceValuePercentageOfPar = true },
            MakeFill("FREE", OrderSide.Sell, 10m, 100m, 0m),
            MakeFill("UNKNOWN", OrderSide.Sell, 80m, 100m)
        ]);

        report.CostSummary.TotalFills.Should().Be(3);
        report.CostSummary.CommissionRateBps.Should().Be(-1);
        var coverage = report.CostSummary.CommissionCoverage;
        coverage.ReportedFills.Should().Be(2);
        coverage.ReportedNotional.Should().Be(2000m);
        coverage.ReportedRateBps.Should().Be(-5m);
        var symbols = report.SymbolSummaries.ToDictionary(s => s.Symbol);
        symbols["FREE"].CommissionCoverage.ReportedRateBps.Should().Be(0m);
        symbols["UNKNOWN"].CommissionCoverage.ReportedRateBps.Should().BeNull();
        symbols["BOND"].CommissionCoverage.ReportedRateBps.Should().Be(-10m);
    }

    [Fact]
    public void Generate_MissingFeesCannotCreateAnOutlierAmongIdenticalReportedRates()
    {
        var fills = new decimal?[] { null, null, null, 1m, 1m }
            .Select(fee => MakeFill("A", OrderSide.Buy, 10m, 100m, fee)).ToArray();
        SessionTcaReporter.Generate("s", "strategy", fills).Outliers.Should().BeEmpty();
    }

    [Fact]
    public void Generate_TreatsMissingCommissionAsZero()
    {
        var fills = new[] { MakeFill("SPY", OrderSide.Buy, 100m, 400m, commission: null) };

        var report = SessionTcaReporter.Generate("s", "strat", fills);

        report.CostSummary.TotalCommissions.Should().Be(0m);
        report.CostSummary.CommissionRateBps.Should().Be(0.0);
        report.Outliers.Should().BeEmpty();
    }

    [Fact]
    public void Generate_ComputesTimeToFillFromOrderHistory()
    {
        var created = DateTimeOffset.UtcNow;
        var orders = new[]
        {
            MakeOrder("o1", "SPY", OrderSide.Buy, 100m, createdAt: created),
            MakeOrder("o2", "SPY", OrderSide.Buy, 100m, createdAt: created)
        };
        var fills = new[]
        {
            MakeFill("SPY", OrderSide.Buy, 100m, 400m, orderId: "o1", timestamp: created.AddSeconds(2)),
            MakeFill("SPY", OrderSide.Buy, 100m, 400m, orderId: "o2", timestamp: created.AddSeconds(6))
        };

        var report = SessionTcaReporter.Generate("s", "strat", fills, orders);

        report.ExecutionQuality.TimedFillCount.Should().Be(2);
        report.ExecutionQuality.MedianTimeToFillSeconds.Should().BeApproximately(4.0, 0.001);
    }

    [Fact]
    public void Generate_ComputesLimitPriceImprovement()
    {
        var created = DateTimeOffset.UtcNow;
        var orders = new[]
        {
            // Buy limit at 100, filled at 99.90 → 10 bps improvement.
            MakeOrder("buy-order", "SPY", OrderSide.Buy, 100m, limitPrice: 100m, createdAt: created),
            // Sell limit at 200, filled at 200.20 → 10 bps improvement.
            MakeOrder("sell-order", "SPY", OrderSide.Sell, 100m, limitPrice: 200m, createdAt: created)
        };
        var fills = new[]
        {
            MakeFill("SPY", OrderSide.Buy, 100m, 99.90m, orderId: "buy-order", timestamp: created.AddSeconds(1)),
            MakeFill("SPY", OrderSide.Sell, 100m, 200.20m, orderId: "sell-order", timestamp: created.AddSeconds(1))
        };

        var report = SessionTcaReporter.Generate("s", "strat", fills, orders);

        report.ExecutionQuality.OrdersWithLimitPrice.Should().Be(2);
        // Both legs improve by 10 bps; the notional-weighted average stays ≈ 10 bps.
        report.ExecutionQuality.AvgLimitPriceImprovementBps.Should().BeApproximately(10.0, 0.05);
    }

    [Fact]
    public void Generate_AmendedLimitUsesTermsAvailableAtEachFill()
    {
        var start = DateTimeOffset.UnixEpoch;
        var original = MakeOrder("o", "SPY", OrderSide.Buy, 2m, 100m, start);
        var amended = original with { LastUpdatedAt = start.AddSeconds(2), LimitPrice = 105m };
        var first = MakeFill("SPY", OrderSide.Buy, 1m, 99m, orderId: "o", timestamp: start.AddSeconds(1),
            orderQuantity: 2m);
        var second = first with { Timestamp = start.AddSeconds(3), FillPrice = 105m };

        var report = SessionTcaReporter.Generate("s", "strat", [first, second], [original, amended]);

        report.ExecutionQuality.BenchmarkedFillCount.Should().Be(2);
        // 100 bp on 99 dollars, zero on 105 dollars.
        report.ExecutionQuality.AvgLimitPriceImprovementBps.Should().Be(48.53);
        SessionTcaReporter.Generate("s", "strat", [first], [amended])
            .ExecutionQuality.OrdersWithLimitPrice.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Generate_TiedAmendmentsRemainAmbiguousUntilLaterEvidence(bool reverseHistory)
    {
        var start = DateTimeOffset.UnixEpoch;
        var original = MakeOrder("o", "SPY", OrderSide.Buy, 100m, 100m, start) with { FilledQuantity = 5m };
        var amended = original with { LastUpdatedAt = start.AddSeconds(1), LimitPrice = 105m };
        var conflict = amended with { LimitPrice = 110m };
        var settled = amended with { LastUpdatedAt = start.AddSeconds(3), FilledQuantity = 30m };
        OrderState[] history = [original, amended, conflict, settled];
        if (reverseHistory)
            Array.Reverse(history);
        var fill = MakeFill("SPY", OrderSide.Buy, 10m, 105m, orderId: "o", timestamp: start.AddSeconds(1),
            orderQuantity: 100m);
        var afterConflict = fill with { Timestamp = start.AddSeconds(2) };
        var afterResolution = fill with { Timestamp = start.AddSeconds(4) };

        var report = SessionTcaReporter.Generate("s", "strat", [fill, afterConflict, afterResolution], history);

        // Three ten-share executions at $105. Only the last has an unambiguous $105 limit.
        report.CostSummary.TotalBuyNotional.Should().Be(3150m);
        report.ExecutionQuality.BenchmarkedFillCount.Should().Be(1);
        report.ExecutionQuality.AvgLimitPriceImprovementBps.Should().Be(0);
        SessionTcaReporter.Generate("s", "strat", [fill], [original, amended])
            .ExecutionQuality.BenchmarkedFillCount.Should().Be(0);
    }

    [Fact]
    public void Generate_AuthoritativeFillTermsIncludeAnExplicitlyAbsentLimit()
    {
        var start = DateTimeOffset.UnixEpoch;
        var fill = MakeFill("SPY", OrderSide.Sell, 1m, 101m, orderId: "o", timestamp: start.AddSeconds(1))
            with
        { HasOrderTerms = true, OrderLimitPrice = 100m };
        var snapshot = MakeOrder("o", "SPY", OrderSide.Sell, 1m, 90m, start);

        SessionTcaReporter.Generate("s", "strat", [fill])
            .ExecutionQuality.AvgLimitPriceImprovementBps.Should().Be(100);
        SessionTcaReporter.Generate("s", "strat", [fill with { OrderLimitPrice = null }], [snapshot])
            .ExecutionQuality.OrdersWithLimitPrice.Should().Be(0);
    }

    [Fact]
    public void Generate_CumulativeQuantitySequence_IsConvertedToIncrements()
    {
        var start = DateTimeOffset.UtcNow;
        // IB-style running totals: a 40-share partial then a 100-share final report
        // describe 100 executed shares (40 @ 400 + 60 @ 401), not 140.
        var fills = new[]
        {
            MakeFill("SPY", OrderSide.Buy, 40m, 400m, commission: 0.4m,
                orderId: "ib-1", timestamp: start,
                reportType: ExecutionReportType.PartialFill, orderQuantity: 100m),
            MakeFill("SPY", OrderSide.Buy, 100m, 401m, commission: 0.6m,
                orderId: "ib-1", timestamp: start.AddSeconds(1),
                orderQuantity: 100m)
        };

        var report = SessionTcaReporter.Generate("s", "strat", fills);

        report.CostSummary.TotalFills.Should().Be(2);
        // 40 × 400 + 60 × 401 = 40,060
        report.CostSummary.TotalBuyNotional.Should().Be(40_060m);
        report.CostSummary.TotalCommissions.Should().Be(1.0m);
        // VWAP = 40,060 / 100 = 400.6
        report.SymbolSummaries[0].AvgBuyPrice.Should().Be(400.6m);
    }

    [Fact]
    public void Generate_IncrementalSequenceSummingToOrderQuantity_IsUnchanged()
    {
        var start = DateTimeOffset.UtcNow;
        // Incremental tape: two partials of 40 + 60 against a 100-share order.
        var fills = new[]
        {
            MakeFill("SPY", OrderSide.Buy, 40m, 400m, orderId: "p-1", timestamp: start,
                reportType: ExecutionReportType.PartialFill, orderQuantity: 100m),
            MakeFill("SPY", OrderSide.Buy, 60m, 401m, orderId: "p-1", timestamp: start.AddSeconds(1),
                orderQuantity: 100m)
        };

        var report = SessionTcaReporter.Generate("s", "strat", fills);

        report.CostSummary.TotalBuyNotional.Should().Be(40m * 400m + 60m * 401m);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Generate_CumulativePartialsOnWorkingOrder_AreNormalizedUsingOrderHistory(int snapshotSecond)
    {
        var start = DateTimeOffset.UtcNow;
        // In-progress IB-style order: cumulative partials 10 then 20 on a 100-share order.
        // The sum (30) does not exceed the order quantity, so the order history's executed
        // quantity (20) is the disambiguating signal.
        var fills = new[]
        {
            MakeFill("SPY", OrderSide.Buy, 10m, 400m, orderId: "ib-w1", timestamp: start,
                reportType: ExecutionReportType.PartialFill, orderQuantity: 100m),
            MakeFill("SPY", OrderSide.Buy, 20m, 401m, orderId: "ib-w1", timestamp: start.AddSeconds(1),
                reportType: ExecutionReportType.PartialFill, orderQuantity: 100m)
        };
        var orders = new[]
        {
            MakeOrder("ib-w1", "SPY", OrderSide.Buy, 100m, createdAt: start) with { FilledQuantity = 20m, LastUpdatedAt = start.AddSeconds(snapshotSecond) }
        };

        var report = SessionTcaReporter.Generate("s", "strat", fills, orders);

        // 10 @ 400 + 10 @ 401 = 8,010 — not 10 @ 400 + 20 @ 401 = 12,020.
        report.CostSummary.TotalBuyNotional.Should().Be(8_010m);
        report.CostSummary.TotalFills.Should().Be(2);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Generate_PartialOrderSnapshotWithoutFinalOrdering_PreservesBothIncrements(int snapshotSecond)
    {
        var start = DateTimeOffset.UtcNow;
        var fills = new[]
        {
            MakeFill("SPY", OrderSide.Buy, 10m, 400m, orderId: "working", timestamp: start,
                reportType: ExecutionReportType.PartialFill, orderQuantity: 100m),
            MakeFill("SPY", OrderSide.Buy, 10m, 401m, orderId: "working", timestamp: start.AddSeconds(2),
                reportType: ExecutionReportType.PartialFill, orderQuantity: 100m)
        };
        var order = MakeOrder("working", "SPY", OrderSide.Buy, 100m, createdAt: start)
            with
        { FilledQuantity = 10m, LastUpdatedAt = start.AddSeconds(snapshotSecond) };

        var report = SessionTcaReporter.Generate("s", "strat", fills, new[] { order });

        report.CostSummary.TotalBuyNotional.Should().Be(8_010m);
        report.CostSummary.TotalFills.Should().Be(2);
    }

    [Fact]
    public void Generate_IncrementalPartialFillsOnWorkingOrder_AreUnchanged()
    {
        var start = DateTimeOffset.UtcNow;
        // Working order: only 30 of 100 shares filled so far across two increments.
        var fills = new[]
        {
            MakeFill("SPY", OrderSide.Buy, 10m, 400m, orderId: "w-1", timestamp: start,
                reportType: ExecutionReportType.PartialFill, orderQuantity: 100m),
            MakeFill("SPY", OrderSide.Buy, 20m, 400m, orderId: "w-1", timestamp: start.AddSeconds(1),
                reportType: ExecutionReportType.PartialFill, orderQuantity: 100m)
        };

        var report = SessionTcaReporter.Generate("s", "strat", fills);

        report.CostSummary.TotalBuyNotional.Should().Be(30m * 400m);
        report.CostSummary.TotalFills.Should().Be(2);
    }

    [Fact]
    public void Generate_WithoutOrderHistory_ReturnsEmptyExecutionQuality()
    {
        var fills = new[] { MakeFill("SPY", OrderSide.Buy, 100m, 400m, commission: 1m) };

        var report = SessionTcaReporter.Generate("s", "strat", fills, orders: null);

        report.ExecutionQuality.Should().Be(SessionTcaExecutionQuality.Empty);
    }
}
