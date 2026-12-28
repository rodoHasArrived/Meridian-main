using FluentAssertions;
using Meridian.Application.Accounting;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Xunit;

namespace Meridian.Tests.Ledger;

/// <summary>
/// The daily mark multiplies quantity by price. $1m face at 98.5 would be $98.5m, so a class that
/// needs a quote or multiplier conversion is refused with a reason.
/// </summary>
public sealed class DailyMarkInstrumentSupportTests
{
    private static readonly DateTimeOffset AsOf = new(2026, 7, 3, 21, 0, 0, TimeSpan.Zero);
    private static readonly DailyPortfolioPricingPolicy Policy = new(
        "fund-alpha", "vp-1", "Daily fair value", "market-close", "cfo", AsOf.AddDays(-30));

    [Theory]
    [InlineData("Bond", "percent of par")]
    [InlineData("TreasuryBill", "percent of par")]
    [InlineData("Option", "contract multiplier")]
    [InlineData("Future", "contract multiplier")]
    public async Task PercentOfParAndContracts_BlockTheRunWithAReason(string assetClass, string reason)
    {
        var run = await PrepareAsync(assetClass);

        run.HasDraft.Should().BeFalse();
        run.Projection.Should().BeNull();
        run.RejectedMarks.Should().ContainSingle().Which.Reason.Should().Contain(assetClass).And.Contain(reason);
        run.MarkFreshness.Should().ContainSingle().Which.Status.Should().Be("ReviewRequired");
    }

    [Theory]
    [InlineData("Equity")]
    [InlineData(null)]
    [InlineData("OtcInstrument")]
    public async Task PerUnitAndUnclassified_AreUnchanged(string? assetClass)
    {
        var run = await PrepareAsync(assetClass);

        run.RejectedMarks.Should().BeEmpty();
        run.Projection!.TotalMarketValue.Should().Be(98_500m);
    }

    [Fact]
    public async Task ASpotCommodity_CountedAndQuotedPerUnit_IsMarked()
    {
        var run = await PrepareAsync("Commodity", 1m);

        run.RejectedMarks.Should().BeEmpty();
        run.Projection!.TotalMarketValue.Should().Be(98_500m);
    }

    [Theory]
    [InlineData("Commodity", null, "records no 'contractSize'")]
    [InlineData("Commodity", 1000, "'contractSize' is 1000")]
    [InlineData("Option", 100, "'multiplier' is 100")]
    [InlineData("Future", 1, "variation margin")]
    public async Task ASizeThatIsMissingOrNotOne_BlocksTheRun(string assetClass, int? size, string reason)
    {
        // 5 lots of 1,000 barrels at $70 are $350,000, not $350.
        var run = await PrepareAsync(assetClass, size);

        run.Projection.Should().BeNull();
        run.RejectedMarks.Should().ContainSingle().Which.Reason.Should().Contain(reason);
    }

    [Theory]
    // A repo of 1,000,000 with a mark of 100 is worth its balance, not 100,000,000.
    [InlineData("Repo", "balance")]
    [InlineData("Deposit", "balance")]
    // A 10,000,000 swap marked at 1.25 is not worth 12,500,000.
    [InlineData("Swap", "notional")]
    [InlineData("Swaption", "notional")]
    [InlineData("CapFloor", "notional")]
    [InlineData("CreditDefaultSwap", "notional")]
    [InlineData("FxForward", "currency amount")]
    [InlineData("NonDeliverableForward", "currency amount")]
    [InlineData("FxSpot", "currency amount")]
    [InlineData("CashSweep", "currency amount")]
    [InlineData("PrivateFundInterest", "commitment")]
    [InlineData("CommitmentGuarantee", "commitment")]
    // Quantity times price is a CFD's exposure; its value is the price change since it was opened.
    [InlineData("Cfd", "exposure")]
    public async Task ClassesWhoseValueIsNotQuantityTimesPrice_BlockTheRun(string assetClass, string reason)
    {
        var run = await PrepareAsync(assetClass);

        run.Projection.Should().BeNull();
        run.RejectedMarks.Should().ContainSingle().Which.Reason.Should().Contain(assetClass).And.Contain(reason);
    }

    [Fact]
    public void OnlyShareAndUnitClassesQuotedPerUnit_AndTheStructuredNote_AreMarked()
        // A new asset class is refused until it is added here deliberately.
        => SecurityAssetClassCatalog.AssetClasses.Where(assetClass => DailyMarkInstrumentSupport.RefusalFor(assetClass) is null)
            .Should().BeEquivalentTo("Equity", "PrivateCompanyEquity", "InvestmentFund", "MoneyMarketFund", "CryptoCurrency",
                "RealEstateHolding", "CustomAsset", "OtherSecurity", "StructuredNote");

    [Fact]
    public void AStructuredNote_KeepsItsOwnConversion()
        => DailyMarkInstrumentSupport.RefusalFor("StructuredNote").Should().BeNull();

    [Fact]
    public void TheProjector_RefusesTheSameInstrumentsWhenCalledDirectly()
    {
        var mark = new DailyPortfolioPriceMark("UST10", 1_000_000m, 99m, 98.5m, "dealer", "evidence://mark",
            InstrumentType: "Bond", PriceObservedOn: new DateOnly(2026, 7, 3));

        var act = () => DailyPortfolioPricingProjector.Project(new DailyPortfolioPricingInput(Policy, "2026-07", AsOf, "USD", [mark]));

        act.Should().Throw<InvalidOperationException>().WithMessage("*UST10*percent of par*");
    }

    [Theory]
    [InlineData("Bond")]
    [InlineData("Option")]
    public async Task ASoldHolding_OfAClassTheMarkRefuses_ReleasesWhatEarlierMarksLeft(string assetClass)
    {
        // Zero units are worth zero at any price, so the size of the contract or the quote does not matter.
        var run = await PrepareSoldAsync(assetClass);

        run.RejectedMarks.Should().BeEmpty();
        run.Projection!.NetMarkAdjustment.Should().Be(-500m);
    }

    [Fact]
    public async Task ASoldHolding_ThatIsValuedElsewhere_IsLeftForReviewWithoutBlockingTheOthers()
    {
        var run = await PrepareSoldAsync("Bond", new DailyValuationExclusionDto(SoldId, null, "Bond position valuation", "evidence://bond/1", "controller"));

        run.ExcludedHoldings.Should().BeEmpty("nothing is held whose value could be confirmed");
        run.RejectedMarks.Should().ContainSingle().Which.Reason.Should().Contain("no longer held").And.Contain("remove the exclusion");
        run.Projection!.Lines.Should().ContainSingle("the held shares are still marked");
    }

    private static readonly Guid SoldId = Guid.Parse("66666666-0000-4000-8000-000000000002");

    private static Task<DailyMarkToMarketRun> PrepareSoldAsync(string assetClass, params DailyValuationExclusionDto[] exclusions)
        => new DailyMarkToMarketService(new FixedPrice(), new LeftOnSoldHolding()).PrepareAsync(new DailyMarkToMarketRequest(
            Policy, "2026-07", AsOf, "USD",
            [
                new MarkToMarketPosition("SHR", 100m, 98.5m, InstrumentType: "Equity", SecurityId: Guid.Parse("66666666-0000-4000-8000-000000000001")),
                new MarkToMarketPosition("SOLD", 0m, 0m, InstrumentType: assetClass, SecurityId: SoldId)
            ],
            "ops", "daily close marks")
        { Exclusions = exclusions });

    /// <summary>The shares are carried at their market value; earlier marks left 500 on the sold holding.</summary>
    private sealed class LeftOnSoldHolding : IMarkToMarketCarryingValueSource
    {
        public Task<IReadOnlyDictionary<MarkToMarketCarryingValueKey, MarkToMarketCarryingValue>> GetCarryingValuesAsync(
            MarkToMarketCarryingValueRequest request, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyDictionary<MarkToMarketCarryingValueKey, MarkToMarketCarryingValue>>(request.Positions.ToDictionary(
                MarkToMarketCarryingValueKey.FromPosition,
                static position => new MarkToMarketCarryingValue(position.Symbol == "SOLD" ? 500m : 9_850m, "ledger", AsOf, "evidence://ledger")));
    }

    private static Task<DailyMarkToMarketRun> PrepareAsync(string? assetClass, decimal? size = null)
        => new DailyMarkToMarketService(new FixedPrice()).PrepareAsync(new DailyMarkToMarketRequest(
            Policy, "2026-07", AsOf, "USD",
            [new MarkToMarketPosition("HELD", 1_000m, 99m, InstrumentType: assetClass, SecurityId: Guid.Parse("66666666-0000-4000-8000-000000000001")) { ContractMultiplier = size }],
            "ops", "daily close marks"));

    private sealed class FixedPrice : IMarkPriceSource
    {
        public Task<MarkPriceQuote?> GetMarkPriceAsync(string symbol, DateOnly asOf, CancellationToken ct = default)
            => Task.FromResult<MarkPriceQuote?>(new MarkPriceQuote(98.5m, "dealer", "evidence://mark", asOf));
    }
}
