using FluentAssertions;
using Meridian.Application.Accounting;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Operations;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Ledger;
using Xunit;

namespace Meridian.Tests.Application.Accounting;

/// <summary>
/// Tests grading a closing mark against a second provider's raw close: the price always comes
/// from the primary source, and the second source only sets the confidence.
/// </summary>
public sealed class CrossCheckedMarkPriceSourceTests
{
    private static readonly DateOnly Session = new(2026, 7, 2);

    [Fact]
    public async Task MatchingIntradayPrice_CannotConfirmAnAccountingClose()
    {
        var open = RawBar("polygon", 100m) with
        {
            AggregateWindow = new(UsEquityTradeDate.CalendarStartUtc(Session), "1/day",
                TimeSpan.FromDays(1), "daily", false)
            { IsPartial = true }
        };
        var quote = await Create(Quote(100m), new BarProvider("polygon", [open])).GetMarkPriceAsync("AAPL", Session);

        quote!.Confidence.Should().Be(DailyPortfolioPriceConfidence.Medium);
        quote.EvidenceReference.Should().Be("ref-1&crossCheck=unavailable");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task InvalidPrimary_IsBlockedEvenWithAnIndependentClose(int price)
    {
        var source = Create(Quote(price), Bars("polygon", raw: 101m));
        var quote = await source.GetMarkPriceAsync("AAPL", Session);

        quote!.Price.Should().Be(price);
        quote.Confidence.Should().Be(DailyPortfolioPriceConfidence.Low);
        quote.EvidenceReference.Should().EndWith("&crossCheck=invalidPrice");
        ValuationFreshnessPolicy.Default.Assess("AAPL", null, null, Session, Session, quote.Confidence, quote.Price)
            .BlockReason.Should().Contain("positive");
    }

    [Fact]
    public async Task UnavailableCrossCheck_CannotPromoteAnUnknownConfidenceToMedium()
    {
        var unknown = (DailyPortfolioPriceConfidence)byte.MaxValue;
        var quote = await Create(Quote(100m) with { Confidence = unknown }).GetMarkPriceAsync("AAPL", Session);

        ValuationFreshnessPolicy.Default.Assess("AAPL", null, null, Session, Session, quote!.Confidence, quote.Price)
            .BlockReason.Should().Contain("confidence");
    }

    [Fact]
    public async Task CrossCheck_OverflowIsReviewRequiredAndNeverSubstitutesTheSecondaryPrice()
    {
        const decimal tiny = 0.0000000000000000000000000001m;
        var quote = await Create(Quote(tiny), Bars("polygon", raw: 100m)).GetMarkPriceAsync("AAPL", Session);

        quote!.Price.Should().Be(tiny);
        quote.Confidence.Should().Be(DailyPortfolioPriceConfidence.Low);
        quote.EvidenceReference.Should().EndWith("&crossCheck=unrepresentable");
    }

    [Fact]
    public async Task IndependentRawCloseWithinTolerance_KeepsHighConfidence()
    {
        var source = Create(Quote(100m), Bars("polygon", raw: 100.5m));

        var quote = await source.GetMarkPriceAsync("AAPL", Session);

        quote!.Price.Should().Be(100m, "the booked price always comes from the accounting close");
        quote.Confidence.Should().Be(DailyPortfolioPriceConfidence.High);
        quote.EvidenceReference.Should().StartWith("ref-1&crossCheck=agrees").And.Contain("crossCheckProvider=polygon");
    }

    [Fact]
    public async Task IndependentRawCloseBeyondTolerance_DowngradesToLowSoThePolicyBlocksIt()
    {
        var source = Create(Quote(100m), Bars("polygon", raw: 103m));

        var quote = await source.GetMarkPriceAsync("AAPL", Session);

        quote!.Price.Should().Be(100m);
        quote.Confidence.Should().Be(DailyPortfolioPriceConfidence.Low);
        quote.EvidenceReference.Should().Contain("crossCheck=disagrees").And.Contain("crossCheckClose=103");
        new ValuationFreshnessPolicy().Assess("AAPL", null, null, Session, quote.PriceAsOf, quote.Confidence, quote.Price)
            .BlockReason.Should().Contain("below required Medium");
    }

    [Fact]
    public async Task NoIndependentRawClose_IsMediumAndStillAdmissible()
    {
        var adjustedOnly = new BarProvider("tiingo", [new AdjustedHistoricalBar("AAPL", Session, 90m, 90m, 90m, 90m, 1, "tiingo",
            PriceBasis: HistoricalPriceBasis.SplitAdjusted)]);
        var source = Create(Quote(100m), adjustedOnly, new BarProvider("empty", []));

        var quote = await source.GetMarkPriceAsync("AAPL", Session);

        quote!.Confidence.Should().Be(DailyPortfolioPriceConfidence.Medium, "an adjusted bar is not comparable with a raw close");
        quote.EvidenceReference.Should().Be("ref-1&crossCheck=unavailable");
        new ValuationFreshnessPolicy().Assess("AAPL", null, null, Session, quote.PriceAsOf, quote.Confidence, quote.Price)
            .BlockReason.Should().BeNull();
    }

    [Fact]
    public async Task PrimaryProviderSimulatedOtherSessionAndFailingSources_AreNotIndependentEvidence()
    {
        var samePrimary = Bars("alpaca", raw: 140m);
        var simulated = new BarProvider("synthetic", [RawBar("synthetic", 140m)], simulated: true);
        var otherSession = new BarProvider("polygon", [RawBar("polygon", 140m) with { SessionDate = Session.AddDays(-1) }]);
        var failing = new BarProvider("finnhub", [], failure: new HttpRequestException("down"));
        var agreeing = Bars("stooq", raw: 100m);
        var source = Create(Quote(100m), samePrimary, simulated, otherSession, failing, agreeing);

        var quote = await source.GetMarkPriceAsync("AAPL", Session);

        quote!.Confidence.Should().Be(DailyPortfolioPriceConfidence.High);
        quote.EvidenceReference.Should().Contain("crossCheckProvider=stooq");
    }

    [Fact]
    public async Task NullOrSimulatedPrimary_PassesThroughUnchanged()
    {
        var neverRead = new BarProvider("polygon", [], failure: new InvalidOperationException("must not be read"));
        (await Create(null, neverRead).GetMarkPriceAsync("AAPL", Session)).Should().BeNull();

        var simulated = Quote(100m) with { Provenance = DataProvenance.Simulated, Level = FairValueLevel.Level3 };
        (await Create(simulated, neverRead).GetMarkPriceAsync("AAPL", Session)).Should().BeSameAs(simulated);
    }

    [Fact]
    public void SourceRecordReference_StripsOnlyTheCrossCheckVerdict()
    {
        CrossCheckedMarkPriceSource.SourceRecordReference("meridian://close?sha256=ab&crossCheck=agrees&crossCheckProvider=x")
            .Should().Be("meridian://close?sha256=ab");
        CrossCheckedMarkPriceSource.SourceRecordReference("meridian://close?sha256=ab").Should().Be("meridian://close?sha256=ab");
    }

    private static CrossCheckedMarkPriceSource Create(MarkPriceQuote? primary, params IHistoricalDataProvider[] secondaries)
        => new(new FixedMarkSource(primary), () => secondaries, tolerancePercent: 1m);

    private static MarkPriceQuote Quote(decimal price)
        => new(price, "alpaca", "ref-1", FairValueLevel.Level1, Session);

    private static BarProvider Bars(string name, decimal raw) => new(name, [RawBar(name, raw)]);

    private static AdjustedHistoricalBar RawBar(string source, decimal close)
        => new("AAPL", Session, close, close, close, close, 1_000, source, PriceBasis: HistoricalPriceBasis.Raw);

    private sealed class FixedMarkSource(MarkPriceQuote? quote) : IMarkPriceSource
    {
        public Task<MarkPriceQuote?> GetMarkPriceAsync(string symbol, DateOnly asOf, CancellationToken ct = default)
            => Task.FromResult(quote);
    }

    private sealed class BarProvider(
        string name,
        IReadOnlyList<AdjustedHistoricalBar> bars,
        bool simulated = false,
        Exception? failure = null) : IHistoricalDataProvider
    {
        public string Name => name;
        public string DisplayName => name;
        public string Description => "Cross-check fixture";
        public bool IsSimulated => simulated;

        public Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(
            string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
            => throw new InvalidOperationException("The cross-check reads raw bars through the adjusted-bar route.");

        public Task<IReadOnlyList<AdjustedHistoricalBar>> GetAdjustedDailyBarsAsync(
            string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
            => failure is null ? Task.FromResult(bars) : Task.FromException<IReadOnlyList<AdjustedHistoricalBar>>(failure);
    }
}
