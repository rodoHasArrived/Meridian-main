using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Instruments.FixedIncome;
using Meridian.Storage.FixedIncome;
using NSubstitute;

namespace Meridian.Tests.FixedIncome;

/// <summary>
/// Portfolio alternatives over the real bond model and engine. Expected cash is worked by hand, and trade effects are
/// also checked against a separate full analysis of holdings that already contain the traded position.
/// </summary>
[Trait("Category", "Unit")]
public sealed class AssetLiabilityAlternativeServiceTests : IDisposable
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly Y1 = new(2027, 1, 1);
    private static readonly DateOnly Y2 = new(2028, 1, 1);
    private static readonly DateOnly Y4 = new(2030, 1, 1);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-alm-alt-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task ExtendingIntoALongerBond_ReducesTheRateMismatchButOpensAFundingShortfall()
    {
        var f = new Fixture();
        f.Hold((f.Short, 1_000m, 100m));
        var baseRun = await f.AnalyzeAsync(500m, ("near", Y1, 500m), ("far", Y4, 1_000m));
        var original = JsonSerializer.Serialize(baseRun);

        var result = await f.EvaluateAsync(baseRun, new AlmPortfolioAlternativeDto("Extend",
            [new(f.Short, -1_000m, 100m), new(f.Long, 1_200m, 100m)]));

        var row = result.Alternatives.Single();
        row.Status.Should().Be(AlmAlternativeStatus.Evaluated);
        row.IsComplete.Should().BeTrue(string.Join("; ", row.Issues));
        row.Trades.Select(t => (t.FaceBefore, t.FaceAfter, t.CashChange)).Should().Equal((1_000m, 0m, 1_000m), (0m, 1_200m, -1_200m));
        var usd = row.Currencies.Single();
        // Base: 500 + 50 - 500 = 50; + 1,050 = 1,100; - 1,000 = 100.
        usd.Base.LargestShortfall.Should().Be(0m);
        usd.Base.ClosingLiquidity.Should().Be(100m);
        // Alternative: 300 + 48 - 500 = -152; then 48, 48 and 1,248 of receipts against 1,000.
        usd.Alternative.SettledCash.Should().Be(300m);
        usd.Alternative.FirstShortfallDate.Should().Be(Y1);
        usd.Alternative.LargestShortfall.Should().Be(152m);
        usd.Alternative.ClosingLiquidity.Should().Be(192m);
        var effects = usd.Effects.ToDictionary(e => e.Measure);
        effects[AlmAlternativeMeasure.FundingShortfall].Should().Be(new AlmAlternativeEffectDto(AlmAlternativeMeasure.FundingShortfall, AlmEffectDirection.Worsened, 152m));
        // Headroom moves from the 50 left after the first payment to 152 short.
        effects[AlmAlternativeMeasure.FundingHeadroom].Should().Be(new AlmAlternativeEffectDto(AlmAlternativeMeasure.FundingHeadroom, AlmEffectDirection.Worsened, -202m));
        effects[AlmAlternativeMeasure.ParallelRateExposure].Direction.Should().Be(AlmEffectDirection.Improved);
        effects[AlmAlternativeMeasure.SurplusIncludingCash].Direction.Should().Be(AlmEffectDirection.Unchanged, "both trades are at the value of the bonds");

        // Independent DV01: solve the spread that prices each bond at par, then take the ±1bp central difference.
        var liabilities = Dv01([(1, 500d), (4, 1_000d)], 0d);
        usd.Base.NetDv01!.Value.Should().BeApproximately((decimal)(ParDv01(50d, 1_000d, 2) - liabilities), 0.00001m);
        usd.Alternative.NetDv01!.Value.Should().BeApproximately((decimal)(ParDv01(48d, 1_200d, 4) - liabilities), 0.00001m);
        row.CheckChanges.Should().Contain(c => c.Condition == "Every interim payment funded" && c.Base == AlmCheckStatus.Met && c.Alternative == AlmCheckStatus.NotMet);

        // The retained base and accepted holdings are only read.
        JsonSerializer.Serialize(baseRun).Should().Be(original);
        f.Holdings.ReceivedCalls().Should().OnlyContain(call => call.GetMethodInfo().Name == nameof(IAccountBondHoldingsSource.GetHoldingsAsync));
    }

    [Fact]
    public async Task PurchaseThatStaysFunded_StillReportsTheHeadroomItUses()
    {
        var f = new Fixture { AdditionalDiscounts = [new(FlatAnnualEffectiveRate: 0.03m, Currency: "EUR", AssumptionLabel: "Synthetic EUR rate")] };
        f.Hold((f.Short, 1_000m, 100m));
        var baseRun = await f.AnalyzeAsync(500m, ("near", Y1, 500m), ("far", Y4, 1_000m));
        baseRun.Result.AdditionalLiabilityDiscounts!.Single().Currency.Should().Be("EUR");

        // A run retained before headroom existed has no such block, but its retained measures still reproduce.
        var earlier = baseRun with { Result = baseRun.Result with { FundingResilience = null } };
        var usd = (await f.EvaluateAsync(earlier, new AlmPortfolioAlternativeDto("Buy a little", [new(f.Long, 40m, 100m)])))
            .Alternatives.Single().Currencies.Single();

        // Base: 500 + 50 - 500 = 50 after the first payment. Alternative: 460 + 50 + 1.60 - 500 = 11.60. Neither is short.
        var effects = usd.Effects.ToDictionary(e => e.Measure);
        effects[AlmAlternativeMeasure.FundingShortfall].Direction.Should().Be(AlmEffectDirection.Unchanged);
        usd.Base.FundingHeadroom.Should().Be(50m);
        usd.Alternative.FundingHeadroom.Should().Be(11.60m);
        effects[AlmAlternativeMeasure.FundingHeadroom].Should().Be(new AlmAlternativeEffectDto(AlmAlternativeMeasure.FundingHeadroom, AlmEffectDirection.Worsened, -38.40m));
    }

    [Fact]
    public async Task TradedPortfolio_MatchesASeparateFullAnalysisOfTheSameHoldings()
    {
        var f = new Fixture();
        f.Hold((f.Short, 1_000m, 100m));
        var baseRun = await f.AnalyzeAsync(1_000m, ("near", Y1, 500m), ("far", Y4, 1_000m));

        // Sell 400 at par and buy 700 at 98: cash 1,000 + 400 - 686 = 714.
        var row = (await f.EvaluateAsync(baseRun, new AlmPortfolioAlternativeDto("Barbell",
            [new(f.Short, -400m, 100m), new(f.Long, 700m, 98m)]))).Alternatives.Single();

        f.Hold((f.Short, 600m, 100m), (f.Long, 700m, 98m));
        var oracle = (await f.AnalyzeAsync(714m, ("near", Y1, 500m), ("far", Y4, 1_000m))).Result;
        row.Ladders.Should().BeEquivalentTo(oracle.Ladders);
        row.EconomicPositions.Should().BeEquivalentTo(oracle.EconomicPositions, options => options
            .Using<decimal>(c => c.Subject.Should().BeApproximately(c.Expectation, 0.01m)).WhenTypeIs<decimal>());
        row.Immunization.Select(c => (c.Condition, c.Status)).Should().Equal(oracle.Immunization.Select(c => (c.Condition, c.Status)));
    }

    [Fact]
    public async Task SaleAwayFromRetainedValue_ChangesSurplusByThePriceDifferenceLessCost()
    {
        var f = new Fixture();
        f.Hold((f.Short, 1_000m, 100m));
        var baseRun = await f.AnalyzeAsync(500m, ("near", Y1, 500m));

        var row = (await f.EvaluateAsync(baseRun, new AlmPortfolioAlternativeDto("Sell part", [new(f.Short, -400m, 97m, 3m)]))).Alternatives.Single();

        // Proceeds 388 less 3 cost for bonds retained at 400.
        row.Trades.Single().CashChange.Should().Be(385m);
        var surplus = row.Currencies.Single().Effects.Single(e => e.Measure == AlmAlternativeMeasure.SurplusIncludingCash);
        surplus.Direction.Should().Be(AlmEffectDirection.Worsened);
        surplus.Change!.Value.Should().BeApproximately(-15m, 0.01m);
    }

    [Fact]
    public async Task AssumedCall_LosesLaterCouponsAndOpensAShortfall_WithoutClaimingEconomicValue()
    {
        var f = new Fixture();
        f.Hold((f.Callable, 1_000m, 100m));
        var baseRun = await f.AnalyzeAsync(0m, ("far", Y4, 1_150m));

        var row = (await f.EvaluateAsync(baseRun, new AlmPortfolioAlternativeDto("Called in 2028", [])
        { Exercises = [new(f.Callable, AlmExerciseKind.Call, Y2)] })).Alternatives.Single();

        row.Status.Should().Be(AlmAlternativeStatus.Evaluated);
        row.IsComplete.Should().BeFalse("the exercised position has no economic value in the shared model");
        // Redeemed at 101: 1,010; the 2029 and 2030 coupons of 50 are lost.
        var exercise = row.Exercises.Single();
        exercise.RedemptionCash.Should().Be(1_010m);
        exercise.InterestForgone.Should().Be(100m);
        var usd = row.Currencies.Single();
        usd.Base.ClosingLiquidity.Should().Be(50m, "4 × 50 + 1,000 - 1,150");
        usd.Alternative.ClosingLiquidity.Should().Be(-40m, "2 × 50 + 1,010 - 1,150");
        usd.Alternative.LargestShortfall.Should().Be(40m);
        usd.Effects.Single(e => e.Measure == AlmAlternativeMeasure.FundingShortfall).Direction.Should().Be(AlmEffectDirection.Worsened);
        usd.Effects.Where(e => e.Measure is not (AlmAlternativeMeasure.FundingShortfall or AlmAlternativeMeasure.FundingHeadroom)).Should().OnlyContain(e => e.Direction == AlmEffectDirection.Unavailable);
        row.Ladders.Single().Buckets.Sum(b => b.AssetForecastReceipts).Should().Be(1_010m, "a contingent redemption is not a contractual receipt");
        row.Notes.Should().Contain(n => n.Contains("not confirmed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UndeclaredExerciseDate_IsUnavailableAndNamesTheDeclaredDates()
    {
        var f = new Fixture();
        f.Hold((f.Callable, 1_000m, 100m));
        var baseRun = await f.AnalyzeAsync(0m, ("far", Y4, 1_150m));

        var result = await f.EvaluateAsync(baseRun,
            new AlmPortfolioAlternativeDto("Wrong date", []) { Exercises = [new(f.Callable, AlmExerciseKind.Call, Y1)] },
            new AlmPortfolioAlternativeDto("Not a put", []) { Exercises = [new(f.Callable, AlmExerciseKind.Put, Y2)] });

        result.Alternatives.Should().OnlyContain(a => a.Status == AlmAlternativeStatus.Unavailable && a.Currencies.Count == 0 && a.Exercises.Count == 0);
        result.Alternatives[0].Issues.Single().Should().Contain("2028-01-01");
        result.Alternatives[1].Issues.Single().Should().Contain("no supported put dates");
    }

    [Fact]
    public async Task NewMoneyFundsAPurchase_AndAnOverdrawnPurchaseIsReportedNotFinanced()
    {
        var f = new Fixture();
        f.Hold((f.Short, 1_000m, 100m));
        var baseRun = await f.AnalyzeAsync(100m, ("near", Y1, 100m));
        AlmAlternativeTradeDto[] buy = [new(f.Long, 300m, 100m)];

        var result = await f.EvaluateAsync(baseRun, new AlmPortfolioAlternativeDto("Unfunded", buy),
            new AlmPortfolioAlternativeDto("Funded", buy) { Contributions = [new("USD", 250m, "Synthetic sponsor contribution")] });

        var unfunded = result.Alternatives[0].Currencies.Single().Alternative;
        unfunded.SettledCash.Should().Be(-200m);
        unfunded.FirstShortfallDate.Should().Be(Start);
        unfunded.LargestShortfall.Should().Be(238m, "-200 + 50 + 12 of coupons - 100 after the first payment");
        result.Alternatives[0].Notes.Should().Contain(n => n.Contains("USD cash is 200 below zero", StringComparison.Ordinal));
        var funded = result.Alternatives[1].Currencies.Single();
        funded.Alternative.SettledCash.Should().Be(50m);
        funded.Alternative.LargestShortfall.Should().Be(0m);
        funded.Effects.Single(e => e.Measure == AlmAlternativeMeasure.SurplusIncludingCash).Change!.Value.Should().BeApproximately(250m, 0.01m);
    }

    [Fact]
    public async Task ForeignPurchaseWithoutThatCurrencysCash_IsUnavailableRatherThanConverted()
    {
        var f = new Fixture();
        f.Hold((f.Short, 1_000m, 100m));
        f.PinCurve = false;
        var baseRun = await f.AnalyzeAsync(5_000m, ("near", Y1, 100m));

        var result = await f.EvaluateAsync(baseRun, new AlmPortfolioAlternativeDto("Buy euro", [new(f.Euro, 100m, 100m)]),
            new AlmPortfolioAlternativeDto("Unknown bond", [new(Guid.NewGuid(), 100m, 100m)]));

        result.Alternatives.Should().OnlyContain(a => a.Status == AlmAlternativeStatus.Unavailable && a.Currencies.Count == 0);
        result.Alternatives[0].Issues.Single().Should().Contain("EUR opening row");
        result.Alternatives[1].Issues.Single().Should().Contain("cannot be priced");
    }

    [Fact]
    public async Task ShortHolding_CanOnlyBeReducedAndKeepsItsSignedPayments()
    {
        var f = new Fixture();
        f.Hold((f.Short, -1_000m, 100m));
        var baseRun = await f.AnalyzeAsync(1_200m, ("near", Y1, 100m));

        var row = (await f.EvaluateAsync(baseRun, new AlmPortfolioAlternativeDto("Buy back half", [new(f.Short, 500m, 100m)]))).Alternatives.Single();

        // Cash 700; the remaining short pays 25 then 525: 700 - 25 - 100 - 525 = 50. Base: 1,200 - 50 - 100 - 1,050 = 0.
        row.Currencies.Single().Base.ClosingLiquidity.Should().Be(0m);
        row.Currencies.Single().Alternative.ClosingLiquidity.Should().Be(50m);
        foreach (var change in new[] { -1m, 1_001m })
        {
            var act = () => f.EvaluateAsync(baseRun, new AlmPortfolioAlternativeDto("Invalid", [new(f.Short, change, 100m)]));
            await act.Should().ThrowAsync<ArgumentException>().WithMessage("*short holding*");
        }
    }

    [Fact]
    public async Task HoldingWithConflictingTerms_CannotBeSoldIntoFirmCash()
    {
        var f = new Fixture();
        f.Hold((f.Short, 1_000m, 100m));
        f.ReportFactor(0.5m);
        var baseRun = await f.AnalyzeAsync(100m, ("near", Y1, 100m));
        baseRun.Result.Ladders.Single().IsComplete.Should().BeFalse();

        var row = (await f.EvaluateAsync(baseRun, new AlmPortfolioAlternativeDto("Sell all", [new(f.Short, -1_000m, 100m)]))).Alternatives.Single();

        row.Status.Should().Be(AlmAlternativeStatus.Unavailable);
        row.Trades.Should().BeEmpty();
        row.Currencies.Should().BeEmpty();
        row.Issues.Should().ContainSingle().Which.Should().Contain("unresolved terms");
    }

    [Fact]
    public async Task MidPeriodSale_ReceivesAccruedInterest()
    {
        var f = new Fixture { Settlement = new DateOnly(2026, 7, 1) };
        f.Hold((f.Short, 1_000m, 100m));
        var baseRun = await f.AnalyzeAsync(0m, ("near", Y1, 100m));

        var row = (await f.EvaluateAsync(baseRun, new AlmPortfolioAlternativeDto("Sell part", [new(f.Short, -400m, 100m, 1m)]))).Alternatives.Single();

        // Half of a 5% annual coupon on 400 is 10: 400 + 10 - 1.
        row.Trades.Single().AccruedInterest.Should().Be(10m);
        row.Trades.Single().CashChange.Should().Be(409m);
    }

    [Fact]
    public async Task PurchasedBondAssumedPut_IsRedeemedOnThePostTradeFace()
    {
        var f = new Fixture();
        f.Hold((f.Short, 1_000m, 100m));
        var baseRun = await f.AnalyzeAsync(500m, ("near", Y1, 100m));

        var row = (await f.EvaluateAsync(baseRun, new AlmPortfolioAlternativeDto("Buy and put", [new(f.Puttable, 500m, 100m)])
        { Exercises = [new(f.Puttable, AlmExerciseKind.Put, Y2)] })).Alternatives.Single();

        row.Exercises.Single().RedemptionCash.Should().Be(495m, "500 at 99");
        // 500 - 500, then 50 + 25 - 100 and 1,050 + 25 + 495.
        row.Currencies.Single().Alternative.ClosingLiquidity.Should().Be(1_545m);
        row.Currencies.Single().Alternative.LargestShortfall.Should().Be(25m);
    }

    [Fact]
    public void ExerciseWithoutAKind_IsRejectedRatherThanReadAsACall()
    {
        var read = () => JsonSerializer.Deserialize<AlmExerciseAssumptionDto>("""{"SecurityId":"610c497b-6145-4aeb-9530-54ff7289bbfd","ExerciseDate":"2028-01-01"}""");
        read.Should().Throw<JsonException>();
    }

    [Fact]
    public async Task InvalidDefinitions_AreRefused()
    {
        var f = new Fixture();
        f.Hold((f.Short, 1_000m, 100m));
        var baseRun = await f.AnalyzeAsync(100m, ("near", Y1, 100m));
        AlmPortfolioAlternativeDto[][] invalid =
        [
            [],
            [new("Nothing", [])],
            [new(" ", [new(f.Short, -1m, 100m)])],
            [new("Same", [new(f.Short, -1m, 100m)]), new("Same", [new(f.Short, -2m, 100m)])],
            [new("Oversell", [new(f.Short, -1_001m, 100m)])],
            [new("Sell unheld", [new(f.Long, -1m, 100m)])],
            [new("No price", [new(f.Long, 1m, 0m)])],
            [new("Twice", [new(f.Long, 1m, 100m), new(f.Long, 2m, 100m)])],
            [new("Negative cost", [new(f.Long, 1m, 100m, -1m)])],
            [new("Unsourced", []) { Contributions = [new("USD", 1m, " ")] }],
            [new("Past call", []) { Exercises = [new(f.Callable, AlmExerciseKind.Call, Start)] }]
        ];
        foreach (var alternatives in invalid)
        {
            var act = () => f.EvaluateAsync(baseRun, alternatives);
            await act.Should().ThrowAsync<ArgumentException>();
        }
    }

    [Fact]
    public async Task BaseThatNoLongerReproduces_IsRefusedRatherThanCompared()
    {
        var f = new Fixture();
        f.Hold((f.Short, 1_000m, 100m));
        var baseRun = await f.AnalyzeAsync(100m, ("near", Y1, 100m));
        var alternative = new AlmPortfolioAlternativeDto("Sell", [new(f.Short, -100m, 100m)]);

        var older = () => f.EvaluateAsync(baseRun with { Result = baseRun.Result with { MethodologyVersion = "alm-analysis-v4" } }, alternative);
        await older.Should().ThrowAsync<ArgumentException>().WithMessage("*does not reproduce*");
        var otherAccount = () => f.EvaluateAsync(baseRun with { Result = baseRun.Result with { Scope = f.Scope with { BookId = "other" } } }, alternative);
        await otherAccount.Should().ThrowAsync<ArgumentException>().WithMessage("*another account*");
        f.RemoveCurve();
        var lostCurve = () => f.EvaluateAsync(baseRun, alternative);
        await lostCurve.Should().ThrowAsync<ArgumentException>().WithMessage("*does not reproduce*");
    }

    [Fact]
    public async Task ExcludedHolding_KeepsTheAlternativeIncomplete()
    {
        var f = new Fixture { Stress = new("Delayed receipts", AssetReceiptDelayDays: 10) };
        f.Hold((f.Short, 1_000m, 100m));
        f.AddUnidentifiedHolding();
        var baseRun = await f.AnalyzeAsync(100m, ("near", Y1, 100m));

        var row = (await f.EvaluateAsync(baseRun, new AlmPortfolioAlternativeDto("Sell", [new(f.Short, -100m, 100m)]))).Alternatives.Single();

        row.IsComplete.Should().BeFalse();
        var stress = row.FundingStressComparisons!.Single();
        stress.IsComplete.Should().BeFalse();
        stress.BaseInitialFunding.Should().BeNull();
        stress.AlternativeInitialFunding.Should().BeNull();
        stress.BaseRequiredFunding.Should().BeNull();
        stress.AlternativeRequiredFunding.Should().BeNull();
        row.Currencies.Single().Alternative.LargestShortfall.Should().BeNull();
        row.Currencies.Single().Effects.Single(e => e.Measure == AlmAlternativeMeasure.FundingShortfall).Direction.Should().Be(AlmEffectDirection.Unavailable);
    }

    [Fact]
    public async Task Evaluation_SurvivesRetentionAndUsesAReopenedBaseRun()
    {
        var f = new Fixture();
        f.Hold((f.Short, 1_000m, 100m));
        var store = new BondWorkspaceSnapshotStore(_root);
        var baseRun = await f.AnalyzeAsync(500m, ("near", Y1, 500m), ("far", Y4, 1_000m));
        await store.RetainAsync(f.Scope, "asset-liability", baseRun.Result.RunId, baseRun);
        var reopened = (await store.ReadAsync<AssetLiabilityAnalysisSnapshotDto>(f.Scope, "asset-liability", baseRun.Result.RunId))!;
        var request = new AssetLiabilityAlternativesRequest(baseRun.Result.RunId, [new("Extend", [new(f.Long, 300m, 100m)])]) { RunId = "alternatives-1" };

        var result = await f.Service.EvaluateAsync(f.Scope, reopened, request);
        await store.RetainAsync(f.Scope, "asset-liability-alternatives", result.RunId, new AssetLiabilityAlternativesSnapshotDto(request, result));

        var saved = (await store.ReadAsync<AssetLiabilityAlternativesSnapshotDto>(f.Scope, "asset-liability-alternatives", "alternatives-1"))!;
        saved.Result.Should().BeEquivalentTo(result);
        saved.Result.BaseRunId.Should().Be(baseRun.Result.RunId);
        saved.Result.LiabilityProfileContentSha256.Should().Be(baseRun.Result.LiabilityProfileContentSha256);
    }

    [Fact]
    public async Task Cancellation_StopsTheEvaluation()
    {
        var f = new Fixture();
        f.Hold((f.Short, 1_000m, 100m));
        var baseRun = await f.AnalyzeAsync(100m, ("near", Y1, 100m));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var act = () => f.Service.EvaluateAsync(f.Scope, baseRun, new(baseRun.Result.RunId, [new("Sell", [new(f.Short, -100m, 100m)])]), cancelled.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // Independent valuation arithmetic on the retained pillars, sharing no production code.
    [Fact]
    public async Task RetainedHeadroomCannotDisagreeWithTheBaselineUsedForComparison()
    {
        var f = new Fixture();
        f.Hold((f.Short, 1_000m, 100m));
        var run = await f.AnalyzeAsync(500m, ("near", Y1, 500m));
        var headroom = run.Result.FundingResilience!.Single();
        var altered = run with { Result = run.Result with { FundingResilience = [headroom with { Headroom = 999m }] } };
        var compare = () => f.EvaluateAsync(altered, new AlmPortfolioAlternativeDto("Sell", [new(f.Short, -100m, 100m)]));
        await compare.Should().ThrowAsync<ArgumentException>().WithMessage("*does not reproduce*");
    }

    [Theory]
    [InlineData(10, 50, true)]
    [InlineData(11, 1, false)]
    [InlineData(1, 51, false)]
    public async Task AlternativeAndContributionLimitsAreIndependent(int count, int contributions, bool allowed)
    {
        var f = new Fixture();
        f.Hold((f.Short, 1_000m, 100m));
        var run = await f.AnalyzeAsync(100m, ("near", Y1, 100m));
        var choices = Enumerable.Range(0, count).Select(i => new AlmPortfolioAlternativeDto($"Case {i}", [])
        {
            Contributions = Enumerable.Range(0, contributions).Select(j => new AlmCashContributionDto("USD", 1m, $"Synthetic {j}")).ToArray()
        }).ToArray();
        var evaluate = () => f.EvaluateAsync(run, choices);
        if (!allowed)
        {
            await evaluate.Should().ThrowAsync<ArgumentException>();
            return;
        }
        var result = await evaluate();
        result.Alternatives.Should().HaveCount(count);
        result.Alternatives.Should().OnlyContain(a => a.Currencies.Single().Alternative.SettledCash == 150m);
    }

    [Fact]
    public async Task FullFundingDates_RetainFirstRoundedPeakSeparatelyForEachPortfolio()
    {
        var f = new Fixture { Stress = new("Delayed receipts", AssetReceiptDelayDays: 10) };
        f.Hold((f.Short, 1_000m, 100m));
        var run = await f.AnalyzeAsync(460m, ("near", Y1, 600.001m), ("extra", Y1.AddDays(2), 0.001m), ("later", Y2, 50m));
        var sale = new AlmPortfolioAlternativeDto("Sell", [new(f.Short, -100m, 100m)]);
        var request = new AssetLiabilityAlternativesRequest(run.Result.RunId, [sale]);
        var result = await f.Service.EvaluateAsync(f.Scope, run, request);
        var store = new BondWorkspaceSnapshotStore(_root);
        await store.RetainAsync(f.Scope, "asset-liability-alternatives", result.RunId, new AssetLiabilityAlternativesSnapshotDto(request, result));
        var reopened = await store.ReadAsync<AssetLiabilityAlternativesSnapshotDto>(f.Scope, "asset-liability-alternatives", result.RunId);
        var pair = reopened!.Result.Alternatives.Single().FundingStressComparisons!.Single();

        // 140.001 and 140.002 both require 140.01. The 50 coupon covers the later payment.
        pair.Currency.Should().Be("USD");
        pair.BaseFirstShortfall.Should().Be(Y1);
        pair.BaseInitialFunding.Should().Be(140.01m);
        pair.AlternativeInitialFunding.Should().Be(40.01m);
        pair.BaseRequiredFunding.Should().Be(140.01m);
        pair.BaseFullFundingDate.Should().Be(Y1);
        // Sale adds 100 up front but only 45 arrives before the next 50 payment.
        pair.AlternativeFirstShortfall.Should().Be(Y1);
        pair.AlternativeRequiredFunding.Should().Be(45.01m);
        pair.AlternativeFullFundingDate.Should().Be(Y2);

        // Older retained comparisons had totals and dates but no initial installments.
        var legacy = pair with { BaseInitialFunding = null, AlternativeInitialFunding = null };
        var json = JsonSerializer.Serialize(legacy);
        json.Should().NotContain("InitialFunding");
        var historical = JsonSerializer.Deserialize<AlmAlternativeStressDto>(json)!;
        historical.BaseInitialFunding.Should().BeNull();
        historical.AlternativeInitialFunding.Should().BeNull();
        historical.AlternativeRequiredFunding.Should().Be(45.01m);
        historical.AlternativeFullFundingDate.Should().Be(Y2);
    }

    [Fact]
    public async Task ReopenedStress_RecomputesFundingOnTheResizedPositionAndRejectsChangedEvidence()
    {
        var f = new Fixture { Stress = new("Delayed receipts", AssetReceiptDelayDays: 10) };
        f.Hold((f.Short, 1_000m, 100m));
        var run = await f.AnalyzeAsync(460m, ("near", Y1, 500m));
        var store = new BondWorkspaceSnapshotStore(_root);
        await store.RetainAsync(f.Scope, "asset-liability", run.Result.RunId, run);
        var reopened = (await store.ReadAsync<AssetLiabilityAnalysisSnapshotDto>(f.Scope, "asset-liability", run.Result.RunId))!;
        var sale = new AlmPortfolioAlternativeDto("Sell", [new(f.Short, -100m, 100m)]);
        var eval = await f.EvaluateAsync(reopened, sale);
        var comparison = eval.Alternatives.Single().FundingStressComparisons!.Single();
        // Keep closes with 460 + 50 + 1,050 - 500. Sale closes with 560 + 45 + 945 - 500.
        // Both coupons still arrive inside the horizon, but only keep is short before the delayed first coupon.
        comparison.IsComplete.Should().BeTrue();
        comparison.BaseClosing.Should().Be(1_060m);
        comparison.AlternativeClosing.Should().Be(1_050m);
        comparison.BaseFirstShortfall.Should().Be(Y1);
        comparison.BaseInitialFunding.Should().Be(40m);
        comparison.AlternativeInitialFunding.Should().Be(0m);
        comparison.BaseRequiredFunding.Should().Be(40m);
        comparison.AlternativeRequiredFunding.Should().Be(0m);
        comparison.BaseFullFundingDate.Should().Be(Y1);
        comparison.AlternativeFullFundingDate.Should().BeNull();
        comparison.RequiredFundingChange.Should().Be(-40m);
        comparison.AlternativeFirstShortfall.Should().BeNull();
        comparison.Definition.AssetReceiptDelayDays.Should().Be(10);
        var original = reopened.Result;
        var ladder = original.Ladders.Single();
        var stress = original.FundingStresses!.Single();
        var legacy = reopened with
        {
            Result = original with
            {
                Ladders = [ladder with { RetainedFunding = null }],
                FundingStresses = [stress with { Currencies = [stress.Currencies.Single() with { RetainedFunding = null }] }]
            }
        };
        (await f.EvaluateAsync(legacy, sale)).Alternatives.Single().FundingStressComparisons!.Single()
            .RequiredFundingChange.Should().Be(-40m);
        var changed = ladder with { RetainedFunding = ladder.RetainedFunding! with { RequiredFunding = 123m } };
        var corrupted = reopened with { Result = original with { Ladders = [changed] } };
        var replay = () => f.EvaluateAsync(corrupted, sale);
        await replay.Should().ThrowAsync<ArgumentException>().WithMessage("*does not reproduce*");

        var altered = reopened with { Request = reopened.Request with { FundingStresses = [new("Delayed receipts", AssetReceiptDelayDays: 5)] } };
        var compare = () => f.EvaluateAsync(altered, sale);
        await compare.Should().ThrowAsync<ArgumentException>().WithMessage("*does not reproduce*");
    }

    [Fact]
    public async Task DefaultStress_UsesReplacementIdentityAndKeepsTheUnstressedLadderSeparate()
    {
        var f = new Fixture();
        f.Stress = new("Replacement defaults", DefaultedSecurityIds: [f.Long]);
        f.Hold((f.Short, 1_000m, 100m));
        var run = await f.AnalyzeAsync(500m, ("near", Y1, 500m), ("far", Y4, 1_000m));
        var eval = await f.EvaluateAsync(run, new AlmPortfolioAlternativeDto("Switch",
            [new(f.Short, -1_000m, 100m), new(f.Long, 1_000m, 100m)]));
        var row = eval.Alternatives.Single();
        row.Currencies.Single().Alternative.ClosingLiquidity.Should().Be(160m);
        var comparison = row.FundingStressComparisons!.Single();
        row.Notes.Should().Contain(n => n.Contains("Replacement defaults (base)") && n.Contains("changes nothing"));
        comparison.BaseClosing.Should().Be(100m);
        comparison.AlternativeClosing.Should().Be(-1_000m);
        comparison.AlternativeFirstShortfall.Should().Be(Y4);
    }

    private static readonly double[] Factors = [1d, 0.95d, 0.90d, 0.85d, 0.80d];
    private static double Years(int year) => (Start.AddYears(year).DayNumber - Start.DayNumber) / 365d;
    private static double Value(IEnumerable<(int Year, double Amount)> flows, double shift)
        => flows.Sum(f => f.Amount * Factors[f.Year] * Math.Exp(-shift * Years(f.Year)));
    private static double Dv01(IReadOnlyList<(int Year, double Amount)> flows, double spread)
        => (Value(flows, spread - 0.0001d) - Value(flows, spread + 0.0001d)) / 2d;

    private static double ParDv01(double coupon, double face, int years)
    {
        var flows = Enumerable.Range(1, years).Select(y => (y, coupon + (y == years ? face : 0d))).ToArray();
        var (low, high) = (-0.5d, 0.5d);
        for (var i = 0; i < 100; i++)
        {
            var mid = (low + high) / 2d;
            if (Value(flows, mid) > face)
                low = mid;
            else
                high = mid;
        }
        return Dv01(flows, low);
    }

    private sealed class Fixture
    {
        private static readonly DateTimeOffset AsOf = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private readonly Guid _account = Guid.NewGuid();
        private readonly Guid _curveId = Guid.NewGuid();
        private readonly Guid _versionId = Guid.NewGuid();
        private readonly ISecurityCurveStore _curves = Substitute.For<ISecurityCurveStore>();
        private readonly ISecurityMasterQueryService _securities = Substitute.For<ISecurityMasterQueryService>();
        private readonly IBondReferenceService _reference = Substitute.For<IBondReferenceService>();
        private readonly BondWorkflowService _bonds;
        private AccountBondHoldingsSnapshotDto _snapshot = null!;

        public Fixture()
        {
            Scope = new("synthetic-tenant", "synthetic-company", _account.ToString("D"), Guid.NewGuid().ToString("D"), "USD");
            Bond(Short, "2028-01-01", 5m, "USD", callable: false);
            Bond(Long, "2030-01-01", 4m, "USD", callable: false);
            Bond(Callable, "2030-01-01", 5m, "USD", callable: true);
            Bond(Puttable, "2030-01-01", 5m, "USD", callable: false, puttable: true);
            Bond(Euro, "2028-01-01", 3m, "EUR", callable: false);
            var definition = new SecurityCurveDefinitionDto(_curveId, "USD-SYNTHETIC-ALT", SecurityCurveKind.Discount, "USD", null, null,
                "ACT/365", SecurityCurveInterpolation.Linear, "synthetic", null, "operator", AsOf);
            var points = Factors.Select((factor, year) => new SecurityCurvePointDto(Start.AddYears(year), (decimal)factor)).ToArray();
            _curves.GetDefinitionAsync(_curveId, Arg.Any<CancellationToken>()).Returns(definition);
            _curves.GetVersionByIdAsync(_curveId, _versionId, Arg.Any<CancellationToken>()).Returns(new SecurityCurveVersionDto(_versionId, _curveId,
                definition.CurveKey, 1, Start, AsOf, AsOf, "synthetic", "operator", points, SecurityCurveRules.ContentSha256(Start, points)));
            _bonds = new BondWorkflowService(_securities, new StaticBusinessDayCalendarSource([BusinessDayCalendars.WeekendsOnly]), _curves);
            Service = new AssetLiabilityAlternativeService(_bonds, _curves);
        }

        public Guid Short { get; } = Guid.NewGuid();
        public Guid Long { get; } = Guid.NewGuid();
        public Guid Callable { get; } = Guid.NewGuid();
        public Guid Puttable { get; } = Guid.NewGuid();
        public DateOnly Settlement { get; init; } = Start;
        public Guid Euro { get; } = Guid.NewGuid();
        public AccountCashForecastScopeDto Scope { get; }
        public IAccountBondHoldingsSource Holdings { get; } = Substitute.For<IAccountBondHoldingsSource>();
        public AssetLiabilityAlternativeService Service { get; }

        /// <summary>A pinned discount curve applies to every bond of the run, so it blocks a bond in another currency.</summary>
        public AlmFundingStressDto? Stress { get; set; }
        public bool PinCurve { get; set; } = true;

        public IReadOnlyList<AlmLiabilityDiscountDto>? AdditionalDiscounts { get; init; }

        public void RemoveCurve() => _curves.GetVersionByIdAsync(_curveId, _versionId, Arg.Any<CancellationToken>()).Returns((SecurityCurveVersionDto?)null);

        public void Hold(params (Guid Security, decimal Face, decimal Price)[] rows)
        {
            var batch = Guid.NewGuid();
            Publish(new(_account, Start, batch, Sha256Digest.ComputeUtf8("synthetic holdings " + rows.Length), "synthetic-reviewed-statement",
                rows.Select(r => new CustodianPositionLineDto(Guid.NewGuid(), batch, _account, Start, "SYNTHETIC", "CUSIP", Math.Abs(r.Face),
                    Math.Abs(r.Face) * r.Price / 100m, "USD", "Synthetic bond", "Bond", r.Face < 0m, SecurityId: r.Security,
                    Bond: new(Math.Abs(r.Face), Math.Abs(r.Face), 1m, 1m, BondHoldingQuoteBasis.PercentOfCurrentFace, r.Price, false, 0m,
                        InvoiceBasis: BondHoldingInvoiceBasis.Nominal))).ToArray()));
        }

        public void ReportFactor(decimal factor)
            => Publish(_snapshot with
            {
                Positions = _snapshot.Positions.Select(p => p with
                { Bond = p.Bond! with { CurrentFace = p.Bond.OriginalFace * factor, PrincipalFactor = factor } }).ToArray()
            });

        public void AddUnidentifiedHolding()
            => Publish(_snapshot with { Positions = [.. _snapshot.Positions, _snapshot.Positions[0] with { SecurityId = null }] });

        private void Publish(AccountBondHoldingsSnapshotDto snapshot)
        {
            _snapshot = snapshot;
            Holdings.GetHoldingsAsync(_account, Start, AsOf, Arg.Any<CancellationToken>()).Returns(snapshot);
        }

        public async Task<AssetLiabilityAnalysisSnapshotDto> AnalyzeAsync(decimal cash, params (string Id, DateOnly Date, decimal Amount)[] liabilities)
        {
            var request = new AssetLiabilityAnalysisRequest(new BondCalculationContext(AsOf, Settlement, AsOf, null, PinCurve ? [new("Discount", _curveId, _versionId)] : []),
                new AlmLiabilityProfileDto("synthetic-obligations", "Synthetic obligations", "v1", "synthetic fixture", [],
                    liabilities.Select(l => new AlmLiabilityCashFlowDto(l.Id, l.Date, "USD", l.Amount, AlmLiabilityBasis.Contractual, "Scheduled payment")).ToArray()),
                [new("USD", cash, "synthetic settled statement")], new AlmLiabilityDiscountDto(_curveId, _versionId), Y4, AlmBucketFrequency.Annual)
            { RunId = "base-run", KeyRateTenorsYears = [1, 2, 4], AdditionalLiabilityDiscounts = AdditionalDiscounts, FundingStresses = Stress is null ? null : [Stress] };
            var analysis = new AssetLiabilityAnalysisService(new BondPortfolioRiskService(Holdings, _bonds, _reference), _bonds, _curves);
            return new(request, await analysis.AnalyzeAsync(Scope, request));
        }

        public Task<AssetLiabilityAlternativesResult> EvaluateAsync(AssetLiabilityAnalysisSnapshotDto baseRun, params AlmPortfolioAlternativeDto[] alternatives)
            => Service.EvaluateAsync(Scope, baseRun, new(baseRun.Result.RunId, alternatives));

        private void Bond(Guid id, string maturity, decimal coupon, string currency, bool callable, bool puttable = false)
        {
            var terms = new Dictionary<string, object?>
            {
                ["assetClassTermsVersion"] = 3,
                ["issueDate"] = "2026-01-01",
                ["maturity"] = maturity,
                ["couponType"] = "Fixed",
                ["couponRate"] = coupon,
                ["dayCount"] = "30/360",
                ["par"] = 100m,
                ["paymentFrequency"] = "Annual",
                ["isCallable"] = callable,
                ["scheduleConventions"] = new { accrualAdjusted = false, couponRateUnit = "Percent", couponCashBasis = "Level" }
            };
            if (callable)
            {
                terms["callDate"] = "2028-01-01";
                terms["callSchedule"] = new[] { new { callDate = "2028-01-01", callPrice = 101m, exerciseStyle = "European", priceBasis = "PercentOfPar" } };
            }
            if (puttable)
                terms["putSchedule"] = new[] { new { putDate = "2028-01-01", putPrice = 99m, exerciseStyle = "European", priceBasis = "PercentOfPar" } };
            _securities.GetRecordedByIdAsOfAsync(id, AsOf, Arg.Any<CancellationToken>()).Returns(new SecurityDetailDto(id, "Bond",
                SecurityStatusDto.Active, "Synthetic " + maturity, currency, JsonSerializer.SerializeToElement(new { }),
                JsonSerializer.SerializeToElement(terms), [], [], 9, AsOf, null));
        }
    }
}
