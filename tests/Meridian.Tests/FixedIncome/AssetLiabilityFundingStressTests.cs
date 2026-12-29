using FluentAssertions;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FixedIncome;
using Meridian.Instruments.FixedIncome;

namespace Meridian.Tests.FixedIncome;

/// <summary>
/// Funding stress regression fixtures. Every expected balance is walked by hand in the comments,
/// never through the ladder arithmetic under test.
/// </summary>
[Trait("Category", "Unit")]
public sealed class AssetLiabilityFundingStressTests
{
    private static readonly Guid HeldA = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid HeldB = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid NotHeld = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly DateOnly Start = new(2027, 1, 1);
    private static readonly AccountCashForecastScopeDto Scope = new("synthetic-tenant", "synthetic-company",
        Guid.Parse("11111111-1111-1111-1111-111111111111").ToString("D"), Guid.Parse("22222222-2222-2222-2222-222222222222").ToString("D"), "USD");

    [Theory]
    [InlineData(7)]
    [InlineData(20)]
    public void RetainedCash_TracksNewLowsAcrossRecoveriesWithinOneBucket(int peak)
    {
        // Relative to a 10 reserve: -5, +3, -peak, +1.
        var inputs = Inputs(Profile(Flow("payment", Start.AddDays(2), "USD", peak + 3)),
            [Asset(HeldA, "USD", [Receipt(HeldA, Start.AddDays(1), 8m, false), Receipt(HeldA, Start.AddDays(3), peak + 1, false)])],
            [new("USD", 5m, "statement", 10m)]);
        var result = AssetLiabilityEngine.Build(inputs);
        var ladder = result.Ladders.Single();
        var funding = ladder.RetainedFunding!;
        funding.Currency.Should().Be("USD");
        funding.RequiredFunding.Should().Be(peak);
        funding.Observations.Select(x => x.ReserveRelativeBalance).Should().Equal(-5m, 3m, -peak, 1m);
        funding.Observations.Select(x => x.Increment).Should().Equal(5m, 0m, peak - 5m, 0m);
        funding.Observations.Select(x => x.RequiredToDate).Should().Equal(5m, 5m, peak, peak);
        funding.Observations.Should().OnlyContain(x => x.ReserveRelativeBalance + x.RequiredToDate >= 0);
        funding.Receipts.Select(r => r.AdditionalRequirement).Should().Equal(8m, 0m);
        ladder.ReserveBreachEpisodes!.Select(x => x.RecoveryDate).Should().Equal(Start.AddDays(1), Start.AddDays(3));
        ladder.ClosingLiquidity.Should().Be(11m);
        result.FundingResilience!.Single().Headroom.Should().Be(-peak);
    }

    [Theory]
    [InlineData(0, 10, 10, 0)]
    [InlineData(3, 10, 13, 3)]
    [InlineData(8, 10, 18, 8)]
    public void RetainedFunding_ReceiptAfterEarlierDeficit_OnlyAddsIncrementalNeed(
        int payment, int required, int withoutReceipt, int additional)
    {
        var profile = Profile(Flow("payment", Start.AddDays(2), "USD", payment));
        AlmOpeningLiquidityDto[] opening = [new("USD", 0m, "statement", 10m)];
        var asset = Asset(HeldA, "USD", [Receipt(HeldA, Start.AddDays(1), 8m, false)]);
        var funding = AssetLiabilityEngine.Build(Inputs(profile, [asset], opening)).Ladders.Single().RetainedFunding!;
        var receipt = funding.Receipts.Single();

        funding.RequiredFunding.Should().Be(required);
        receipt.RequiredWithoutReceipt.Should().Be(withoutReceipt);
        receipt.AdditionalRequirement.Should().Be(additional);

        var rebuilt = AssetLiabilityEngine.Build(Inputs(profile, [], opening)).Ladders.Single().RetainedFunding!;
        rebuilt.RequiredFunding.Should().Be(receipt.RequiredWithoutReceipt);
    }

    [Fact]
    public void RetainedCash_RoundsUpCumulativeNeedsAndWithholdsIncompleteCurrencies()
    {
        var inputs = Inputs(Profile(Flow("first", Start, "USD", 0.001m), Flow("second", Start.AddDays(1), "USD", 0.004m),
            Flow("unknown", Start.AddDays(1), "EUR", null)), [],
            [new("USD", 0m, "statement"), new("EUR", 0m, "statement")]);
        var ladders = AssetLiabilityEngine.Build(inputs).Ladders;
        var usd = ladders.Single(x => x.Currency == "USD").RetainedFunding!;
        usd.Observations.Select(x => x.Increment).Should().Equal(0.01m, 0m);
        usd.RequiredFunding.Should().Be(0.01m);
        ladders.Single(x => x.Currency == "EUR").RetainedFunding.Should().BeNull();
    }

    [Fact]
    public void DelayedReceipts_DeepenTheInterimDeficitWithoutChangingTheFinalBalance()
    {
        // Fixture A with every asset receipt paid ten days late:
        // Jan 20: 10,000 - 50,000 = -40,000; Jan 25: +20,000 = -20,000;
        // Feb 20: -40,000 = -60,000; Feb 25: +80,000 = 20,000.
        var result = AssetLiabilityEngine.Build(FixtureA() with { FundingStresses = [new("receipts ten days late", AssetReceiptDelayDays: 10)] });

        var row = result.FundingStresses.Should().ContainSingle().Which.Currencies.Should().ContainSingle().Which;
        row.FirstShortfallDate.Should().Be(new DateOnly(2027, 1, 20));
        row.LargestShortfall.Should().Be(60_000m);
        row.RetainedFunding!.RequiredFunding.Should().Be(60_000m);
        row.RetainedFunding.Observations.Sum(x => x.Increment).Should().Be(60_000m);
        row.ClosingLiquidity.Should().Be(20_000m);
        row.ClosingLiquidityChange.Should().Be(0m);
        row.NewShortfall.Should().BeFalse("the base ladder already breaches the reserve in January");
        row.ReceiptsPushedBeyondHorizon.Should().Be(0);
        row.IsComplete.Should().BeTrue();

        // The base ladder is reported unchanged: its worst gap is still 20,000.
        result.Ladders.Single().LargestShortfall.Should().Be(20_000m);
        result.FundingStresses![0].MethodologyVersion.Should().Be("alm-funding-stress-v1");
    }

    [Fact]
    public void ReceiptsDelayedPastTheHorizon_LeaveTheLadderAndAreCounted()
    {
        // Twenty days late: Jan 15 -> Feb 4 and Feb 15 -> Mar 7 (beyond the Feb 28 horizon).
        // Jan 20: -40,000; Feb 4: -20,000; Feb 20: -60,000. Closing -60,000 against a base of 20,000.
        var result = AssetLiabilityEngine.Build(FixtureA() with { FundingStresses = [new("receipts twenty days late", AssetReceiptDelayDays: 20)] });

        var row = result.FundingStresses!.Single().Currencies.Single();
        row.ReceiptsPushedBeyondHorizon.Should().Be(1);
        row.ClosingLiquidity.Should().Be(-60_000m);
        row.ClosingLiquidityChange.Should().Be(-80_000m);
        row.LargestShortfall.Should().Be(60_000m);
        row.RetainedFunding!.RequiredFunding.Should().Be(60_000m);
        row.RetainedFunding.Observations.Sum(x => x.Increment).Should().Be(60_000m);
    }

    [Fact]
    public void ProjectedLiabilityStress_ScalesAndAcceleratesOnlyProjectedFlows()
    {
        var profile = new AlmLiabilityProfileDto("synthetic-profile", "Synthetic obligations", "v1", "synthetic actuarial file",
            ["Synthetic withdrawal assumption"],
        [
            new("loan", Start.AddDays(30), "USD", 100m, AlmLiabilityBasis.Contractual, "Scheduled payment"),
            new("withdrawals", Start.AddDays(60), "USD", 200m, AlmLiabilityBasis.Projected, "Expected withdrawal")
        ]);
        var inputs = Inputs(profile, [], [new("USD", 350m, "statement")]) with
        {
            FundingStresses = [new("withdrawal surge", ProjectedLiabilityIncreasePercent: 50m, ProjectedLiabilityAccelerationDays: 90)]
        };

        // Base: 350 - 100 (day 30) - 200 (day 60) = 50, never below zero.
        // Stress: the projected 200 becomes 300 and moves from day 60 to the start (day -30 is clamped):
        // start: 350 - 300 = 50; day 30: 50 - 100 = -50. The contractual 100 is not scaled.
        var result = AssetLiabilityEngine.Build(inputs);
        result.Ladders.Single().ClosingLiquidity.Should().Be(50m);
        result.Ladders.Single().FirstShortfallDate.Should().BeNull();

        var row = result.FundingStresses!.Single().Currencies.Single();
        row.LiabilityFlowsStressed.Should().Be(1);
        var withdrawal = row.Movements!.Single(m => m.FlowId == "withdrawals");
        withdrawal.OriginalAmount.Should().Be(-200m);
        withdrawal.StressedAmount.Should().Be(-300m);
        withdrawal.StressedEffectiveDate.Should().Be(Start);
        row.Movements!.Single(m => m.FlowId == "loan").StressedAmount.Should().Be(-100m);
        row.FirstShortfallDate.Should().Be(Start.AddDays(30));
        row.LargestShortfall.Should().Be(50m);
        row.ClosingLiquidity.Should().Be(-50m);
        row.ClosingLiquidityChange.Should().Be(-100m);
        row.NewShortfall.Should().BeTrue();
        row.Issues.Should().NotContain(i => i.Contains("before the analysis start"), "acceleration never makes a flow overdue");
    }

    [Fact]
    public void ContractualOnlyProfile_IsNotScaledAndTheNoEffectIsDisclosed()
    {
        var result = AssetLiabilityEngine.Build(FixtureA() with { FundingStresses = [new("surge", ProjectedLiabilityIncreasePercent: 100m)] });

        var stress = result.FundingStresses!.Single();
        stress.Currencies.Single().LiabilityFlowsStressed.Should().Be(0);
        stress.Currencies.Single().ClosingLiquidityChange.Should().Be(0m);
        stress.Notes.Should().ContainSingle(n => n.Contains("Every liability flow is contractual"));
    }

    [Fact]
    public void DefaultedHolding_LosesEveryReceiptAndUnknownIdsAreReported()
    {
        // Opening 100; A pays 60 on day 10; B pays 70 on day 20; liability 150 on day 25.
        // Base: 100 + 60 + 70 - 150 = 80. Defaulting B: 100 + 60 - 150 = 10, which is below the reserve of 20.
        var assets = new[]
        {
            Asset(HeldA, "USD", [Receipt(HeldA, Start.AddDays(10), 60m, false)]),
            Asset(HeldB, "USD", [Receipt(HeldB, Start.AddDays(20), 70m, false)])
        };
        var inputs = Inputs(Profile(Flow("payment", Start.AddDays(25), "USD", 150m)), assets, [new("USD", 100m, "statement", 20m)]) with
        {
            FundingStresses = [new("issuer B default", DefaultedSecurityIds: [HeldB, NotHeld])]
        };

        var stress = AssetLiabilityEngine.Build(inputs).FundingStresses!.Single();
        var row = stress.Currencies.Single();
        row.ReceiptsRemoved.Should().Be(1);
        var removed = row.Movements!.Single(m => m.SecurityId == HeldB);
        removed.Reason.Should().Be("Security default");
        removed.StressedEffectiveDate.Should().BeNull();
        removed.StressedAmount.Should().BeNull();
        row.ClosingLiquidity.Should().Be(10m);
        row.FirstShortfallDate.Should().Be(Start.AddDays(25));
        row.LargestShortfall.Should().Be(10m);
        row.NewShortfall.Should().BeTrue();
        stress.Notes.Should().ContainSingle(n => n.Contains(NotHeld.ToString("D")));
    }

    [Fact]
    public void DefaultedShortHolding_KeepsThePaymentsOwedSoTheStressNeverFlattersLiquidity()
    {
        // A short holding owes 30 on day 10 (a negative receipt). Opening 100, liability 50 on day 20.
        // Base and stress alike: 100 - 30 - 50 = 20. Removing the owed 30 would wrongly show 50.
        var shortHolding = Asset(HeldB, "USD", [Receipt(HeldB, Start.AddDays(10), -30m, false)]);
        var inputs = Inputs(Profile(Flow("payment", Start.AddDays(20), "USD", 50m)), [shortHolding], [new("USD", 100m, "statement")]) with
        {
            FundingStresses = [new("short issuer default", DefaultedSecurityIds: [HeldB])]
        };

        var row = AssetLiabilityEngine.Build(inputs).FundingStresses!.Single().Currencies.Single();
        row.ReceiptsRemoved.Should().Be(0);
        row.ClosingLiquidity.Should().Be(20m);
        row.ClosingLiquidityChange.Should().Be(0m);
    }

    [Fact]
    public void DelayedReceipts_KeepShortHoldingPaymentsOnTheirDueDate()
    {
        // A short holding owes 30 on day 10. Opening 100, liability 90 on day 15, horizon day 20, receipts 15 days late.
        // Only positive receipts are delayed, so the payment stays on day 10: 100 - 30 - 90 = -20.
        // Delaying the payment to day 25 (past the horizon) would wrongly show 100 - 90 = 10.
        var shortHolding = Asset(HeldB, "USD", [Receipt(HeldB, Start.AddDays(10), -30m, false)]);
        var inputs = Inputs(Profile(Flow("payment", Start.AddDays(15), "USD", 90m)), [shortHolding], [new("USD", 100m, "statement")],
            Start.AddDays(20)) with
        {
            FundingStresses = [new("receipts fifteen days late", AssetReceiptDelayDays: 15)]
        };

        var row = AssetLiabilityEngine.Build(inputs).FundingStresses!.Single().Currencies.Single();
        row.ClosingLiquidity.Should().Be(-20m);
        row.ClosingLiquidityChange.Should().Be(0m);
        row.ReceiptsPushedBeyondHorizon.Should().Be(0);
    }

    [Fact]
    public void ExcludingForecastReceipts_RemovesOnlyCurveProjectedReceipts()
    {
        // Opening 0; contractual 40 and forecast 50 on day 10; liability 60 on day 15.
        // Base: 0 + 90 - 60 = 30. Without forecasts: 0 + 40 - 60 = -20.
        var asset = Asset(HeldA, "USD", [Receipt(HeldA, Start.AddDays(10), 40m, false), Receipt(HeldA, Start.AddDays(10), 50m, true)]);
        var inputs = Inputs(Profile(Flow("payment", Start.AddDays(15), "USD", 60m)), [asset], [new("USD", 0m, "statement")]) with
        {
            FundingStresses = [new("no floating forecasts", ExcludeForecastReceipts: true)]
        };

        var row = AssetLiabilityEngine.Build(inputs).FundingStresses!.Single().Currencies.Single();
        row.ReceiptsRemoved.Should().Be(1);
        row.ClosingLiquidity.Should().Be(-20m);
        var excluded = row.Movements!.Single(m => m.Basis == "Forecast");
        excluded.FlowId.Should().Be("asset:0:1");
        excluded.OriginalAmount.Should().Be(50m);
        excluded.StressedEffectiveDate.Should().BeNull();
        excluded.Reason.Should().Be("Forecast excluded");
        row.ClosingLiquidityChange.Should().Be(-50m);
        row.LargestShortfall.Should().Be(20m);
    }

    [Fact]
    public void UnavailableLiabilityAmount_KeepsTheStressedLadderIncomplete()
    {
        var inputs = Inputs(Profile(Flow("known", Start.AddDays(5), "USD", 10m), Flow("unknown", Start.AddDays(10), "USD", null)),
            [Asset(HeldA, "USD", [Receipt(HeldA, Start.AddDays(20), 100m, false)])], [new("USD", 50m, "statement")]) with
        {
            FundingStresses = [new("late receipts", AssetReceiptDelayDays: 5)]
        };

        var row = AssetLiabilityEngine.Build(inputs).FundingStresses!.Single().Currencies.Single();
        row.IsComplete.Should().BeFalse();
        row.ClosingLiquidity.Should().BeNull("a missing payment is never read as zero");
        row.ClosingLiquidityChange.Should().BeNull();
        row.NewShortfall.Should().BeNull();
        var unknown = row.Movements!.Single(m => m.FlowId == "unknown");
        unknown.StressedAmount.Should().BeNull();
        unknown.StressedEffectiveDate.Should().Be(Start.AddDays(10));
        unknown.Reason.Should().Contain("unavailable");
    }

    [Fact]
    public void Stresses_FundEachCurrencyOnlyFromItsOwnCash()
    {
        // Fixture E: USD 100,000 and EUR 20,000 settled; a EUR 35,000 payment leaves a EUR 15,000 gap.
        // Delaying the only (USD) receipt cannot help or hurt EUR, and USD is never converted.
        var inputs = Inputs(Profile(Flow("eur", Start.AddDays(10), "EUR", 35_000m)),
            [Asset(HeldA, "USD", [Receipt(HeldA, Start.AddDays(5), 1_000m, false)])],
            [new("USD", 100_000m, "statement"), new("EUR", 20_000m, "statement")]) with
        {
            FundingStresses = [new("late", AssetReceiptDelayDays: 3)]
        };

        var rows = AssetLiabilityEngine.Build(inputs).FundingStresses!.Single().Currencies;
        rows.Single(r => r.Currency == "EUR").Movements.Should().ContainSingle().Which.FlowId.Should().Be("eur");
        rows.Single(r => r.Currency == "USD").Movements.Should().ContainSingle().Which.SecurityId.Should().Be(HeldA);
        rows.Single(r => r.Currency == "EUR").LargestShortfall.Should().Be(15_000m);
        rows.Single(r => r.Currency == "EUR").NewShortfall.Should().BeFalse();
        rows.Single(r => r.Currency == "USD").ClosingLiquidity.Should().Be(101_000m);
    }

    [Fact]
    public void Stresses_LeaveTheBaseResultAndReinvestmentPathUnchanged()
    {
        var plain = AssetLiabilityEngine.Build(FixtureA() with { Reinvestment = [new("USD", 0.05m, "synthetic 5%")] });
        var stressed = AssetLiabilityEngine.Build(FixtureA() with
        {
            Reinvestment = [new("USD", 0.05m, "synthetic 5%")],
            FundingStresses = [new("late", AssetReceiptDelayDays: 10)]
        });

        stressed.Ladders.Should().BeEquivalentTo(plain.Ladders);
        stressed.EconomicPositions.Should().BeEquivalentTo(plain.EconomicPositions);
        stressed.Immunization.Should().BeEquivalentTo(plain.Immunization);
        stressed.MethodologyVersion.Should().Be(plain.MethodologyVersion);
        plain.FundingStresses.Should().BeNull();
        // The stressed path carries no reinvestment income: 20,000 is the hand-walked contractual closing balance.
        stressed.FundingStresses!.Single().Currencies.Single().ClosingLiquidity.Should().Be(20_000m);
        stressed.Limitations.Should().Contain(l => l.StartsWith("Funding stresses re-run only the contractual ladder"));
    }

    [Theory]
    [InlineData("", 10, 0, "needs a name")]
    [InlineData("noop", 0, 0, "changes nothing")]
    [InlineData("big", 1001, 0, "between 0% and 1000%")]
    [InlineData("late", 0, 4000, "between 0 and 3660 days")]
    public void InvalidStresses_AreRefused(string name, int increase, int delay, string expected)
        => AssetLiabilityEngine.ValidateFundingStresses([new(name, increase, AssetReceiptDelayDays: delay)])
            .Should().Contain(e => e.Contains(expected));

    [Fact]
    public void DuplicateStressNames_AreRefused()
        => AssetLiabilityEngine.ValidateFundingStresses([new("late", AssetReceiptDelayDays: 1), new("late", AssetReceiptDelayDays: 2)])
            .Should().ContainSingle(e => e.Contains("used more than once"));

    [Fact]
    public void ChangedPaymentOutsideTheWindow_ExplainsTheCountWithoutChangingLiquidity()
    {
        var projected = Flow("future", Start.AddDays(90), "USD", 50m) with { Basis = AlmLiabilityBasis.Projected };
        var inputs = Inputs(Profile(projected), [], [new("USD", 0m, "statement")], Start.AddDays(30)) with
        {
            FundingStresses = [new("early", ProjectedLiabilityAccelerationDays: 10)]
        };
        var row = AssetLiabilityEngine.Build(inputs).FundingStresses!.Single().Currencies.Single();
        row.LiabilityFlowsStressed.Should().Be(1);
        row.Movements.Should().ContainSingle().Which.Reason.Should().Contain("Outside funding horizon");
        row.ClosingLiquidity.Should().Be(0m);
    }

    private static AlmEngineInputs FixtureA()
        => Inputs(Profile(Flow("jan", new(2027, 1, 20), "USD", 50_000m), Flow("feb", new(2027, 2, 20), "USD", 40_000m)),
            [Asset(HeldA, "USD", [Receipt(HeldA, new(2027, 1, 15), 20_000m, false), Receipt(HeldA, new(2027, 2, 15), 80_000m, false)])],
            [new("USD", 10_000m, "synthetic settled statement")], new DateOnly(2027, 2, 28));

    private static AlmEngineInputs Inputs(AlmLiabilityProfileDto profile, IReadOnlyList<AlmAssetPositionDto> assets,
        IReadOnlyList<AlmOpeningLiquidityDto> opening, DateOnly? horizon = null)
        => new("run", Scope, new(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), Start, new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero)),
            Start, horizon ?? new DateOnly(2027, 12, 31), null, null, profile, null, assets, opening, AlmBucketFrequency.Monthly, 100m,
            [new(Start.AddYears(2), -25m), new(Start.AddYears(10), 25m)], 10m, [], new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero));

    private static AlmLiabilityProfileDto Profile(params AlmLiabilityCashFlowDto[] flows)
        => new("synthetic-profile", "Synthetic obligations", "v1", "synthetic fixture", [], flows);

    private static AlmLiabilityCashFlowDto Flow(string id, DateOnly date, string currency, decimal? amount)
        => new(id, date, currency, amount, AlmLiabilityBasis.Contractual, "Scheduled payment");

    private static AlmAssetCashFlowDto Receipt(Guid securityId, DateOnly date, decimal amount, bool forecast)
        => new(securityId, date, "USD", 0m, amount, forecast);

    private static AlmAssetPositionDto Asset(Guid securityId, string currency, IReadOnlyList<AlmAssetCashFlowDto> flows)
        => new(securityId, currency, 1m, null, null, [], flows, false, true, []);
}
