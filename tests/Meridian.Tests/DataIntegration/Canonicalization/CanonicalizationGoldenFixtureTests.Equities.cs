using FluentAssertions;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.DataIntegration.Canonicalization;
using Meridian.Domain.Events;
using Xunit;

namespace Meridian.Tests.DataIntegration.Canonicalization;

public sealed partial class CanonicalizationGoldenFixtureTests
{
    private static MarketEvent StockPrint(string source, string venue, string feed, string? tape, params string[] conditions)
    {
        var at = new DateTimeOffset(2026, 12, 30, 22, 43, 45, TimeSpan.Zero);
        var trade = new Trade(at, "AAPL", 25m, 17, AggressorSide.Unknown, 1, source, venue, conditions)
        {
            Origin = new(feed, new DateOnly(2026, 12, 30), "10", tape)
        };
        return new(at, trade.Symbol, MarketEventType.Trade, trade, 1, source);
    }

    // Alpaca's trade condition table and Massive's stock modifier glossary use different
    // codes. These comparisons are for stock messages only. A price report is still
    // classified separately by the provider adapter before enrichment.
    [Theory]
    [InlineData("@", "0", "Regular")]
    [InlineData("A", "1", "Acquisition")]
    [InlineData("W", "2", "AveragePrice")]
    [InlineData("E", "3", "AutomaticExecution")]
    [InlineData("B", "4", "Bunched")]
    [InlineData("G", "5", "BunchedSold")]
    [InlineData("C", "7", "Cash")]
    [InlineData("6", "8", "ClosingPrint")]
    [InlineData("X", "9", "CrossTrade")]
    [InlineData("4", "10", "DerivativelyPriced")]
    [InlineData("D", "11", "Distribution")]
    [InlineData("T", "12", "FormT_ExtendedHours")]
    [InlineData("U", "13", "ExtendedHoursOutOfSequence")]
    [InlineData("F", "14", "Intermarket_Sweep")]
    [InlineData("M", "15", "OfficialClose")]
    [InlineData("Q", "16", "OfficialOpen")]
    [InlineData("O", "17", "OpeningPrint")]
    [InlineData("5", "18", "ReopeningPrint")]
    [InlineData("6", "19", "ClosingPrint")]
    [InlineData("N", "20", "NextDay")]
    [InlineData("H", "21", "PriceVariation")]
    [InlineData("P", "22", "PriorReferencePrice")]
    [InlineData("K", "23", "Rule127Or155")]
    [InlineData("K", "24", "Rule127Or155")]
    [InlineData("O", "25", "OpeningPrint")]
    [InlineData("5", "28", "ReopeningPrint")]
    [InlineData("R", "29", "SellerOption")]
    [InlineData("L", "30", "SoldLast")]
    [InlineData("Z", "33", "SoldOutOfSequence")]
    [InlineData("Y", "36", "YellowFlag")]
    [InlineData("I", "37", "OddLot")]
    [InlineData("9", "38", "CorrectedConsolidated")]
    [InlineData("V", "52", "Contingent")]
    [InlineData("7", "53", "QualifiedContingent")]
    public void EquivalentStockConditions_PreserveProviderEvidence(string letter, string number, string expected)
    {
        foreach (var raw in new[]
        {
            StockPrint("ALPACA", "Q", "sip", "C", letter),
            StockPrint("POLYGON", "12", "stocks:live", "3", number)
        })
        {
            var before = (Trade)raw.Payload;
            var key = before.NativeIdentity();
            var result = _canonicalizer.Canonicalize(raw);
            var trade = (Trade)result.Payload;

            trade.CanonicalConditions.Should().ContainSingle().Which.ToString().Should().Be(expected);
            ConditionCodeMapper.ContainsHaltCondition(trade.CanonicalConditions!).Should().BeFalse();
            trade.Aggressor.Should().Be(AggressorSide.Unknown);
            trade.NativeIdentity().Should().Be(key);
            trade.RawConditions.Should().Equal(raw.Source == "ALPACA" ? letter : number);
            before.CanonicalConditions.Should().BeNull();
            result.CanonicalVenue.Should().Be("XNAS");
            result.CanonicalizationVersion.Should().Be(4);
            _canonicalizer.Canonicalize(result).Should().BeSameAs(result);
        }
    }

    [Theory]
    [InlineData("A", "AveragePrice")]
    [InlineData("B", "AveragePrice")]
    [InlineData("C", "Bunched")]
    [InlineData(null, "Unknown")]
    [InlineData("O", "Unknown")]
    public void B_NeedsTheReportingTape(string? tape, string expected)
    {
        var raw = StockPrint("Alpaca", "P", "delayed_sip", tape, "B", "T", "I", "F", "?");
        var trade = (Trade)_canonicalizer.Canonicalize(raw).Payload;
        trade.CanonicalConditions!.Select(x => x.ToString()).Should().Equal(
            expected, "FormT_ExtendedHours", "OddLot", "Intermarket_Sweep", "Unknown");
        trade.RawConditions.Should().Equal("B", "T", "I", "F", "?");
    }

    [Theory]
    [InlineData("V", "IEXG")]
    [InlineData("T", "XNAS")]
    [InlineData("B", "XBOS")]
    [InlineData("Q", "XNAS")]
    [InlineData("C", "XCIS")]
    [InlineData("F", "TXSE")]
    [InlineData("G", "24EQ")]
    [InlineData("H", "EPRL")]
    [InlineData("L", "LTSE")]
    [InlineData("M", "XCHI")]
    [InlineData("X", "XPSX")]
    [InlineData("D", null)]
    public void ExchangeCodes_DoNotChangeTheMeaningOfConditionCodes(string venue, string? mic)
    {
        var raw = StockPrint("ALPACA", venue, "sip", venue == "Q" ? "C" : "B", " ", "V");
        var result = _canonicalizer.Canonicalize(raw);
        result.CanonicalVenue.Should().Be(mic);
        var trade = (Trade)result.Payload;
        trade.Venue.Should().Be(venue);
        trade.CanonicalConditions.Should().Equal(CanonicalTradeCondition.Regular, CanonicalTradeCondition.Contingent);
    }

    [Theory]
    [InlineData("sip", "XBOS")]
    [InlineData("delayed_sip", "XBOS")]
    [InlineData("boats", "OCEA")]
    [InlineData("overnight", null)]
    [InlineData("iex", null)]
    [InlineData("opra", null)]
    [InlineData(null, null)]
    public void ParticipantB_RequiresFeedEvidence(string? feed, string? expected)
    {
        var raw = StockPrint("Alpaca", "B", feed ?? "", null, "@");
        if (feed is null)
            raw = raw with { Payload = ((Trade)raw.Payload) with { Origin = null } };
        _canonicalizer.Canonicalize(raw).CanonicalVenue.Should().Be(expected);
        ((Trade)raw.Payload).Venue.Should().Be("B");
    }

    [Theory]
    [InlineData("iex", "V", "V", 25, 26, "IEXG")]
    [InlineData("iex", "N", "N", 25, 26, null)]
    [InlineData("sip", "X", "X", 25, 26, "XPSX")]
    [InlineData("sip", "B", "B", 25, 26, "XBOS")]
    [InlineData("boats", "B", "B", 25, 26, "OCEA")]
    [InlineData("sip", "V", "Q", 25, 26, null)]
    [InlineData("sip", "D", "D", 25, 26, null)]
    [InlineData("iex", "V", "V", 0, 26, null)]
    [InlineData("iex", "V", "V", 25, 0, null)]
    [InlineData("iex", "V", "V", 0, 0, null)]
    [InlineData("opra", "V", "V", 25, 26, null)]
    public void OnlyTwoAvailableSidesWithSameVenueSupportASharedMic(
        string feed, string bidVenue, string askVenue, int bid, int ask, string? expected)
    {
        var at = new DateTimeOffset(2026, 12, 30, 15, 0, 0, TimeSpan.Zero);
        var quote = new BboQuotePayload(at, "SPY", bid, 1, ask, 1, null, null, 11, Venue: "V")
        {
            Origin = new(feed, feed == "opra" ? QuoteSizeUnit.Contracts : QuoteSizeUnit.RoundLots, null, null, null, null, null, null)
            {
                BidExchangeCode = bidVenue,
                AskExchangeCode = askVenue
            }
        };
        var raw = new MarketEvent(at, quote.Symbol, MarketEventType.BboQuote, quote, 11, "ALPACA");
        var result = _canonicalizer.Canonicalize(raw);
        result.CanonicalVenue.Should().Be(expected);
        result.Payload.Should().BeSameAs(quote);
        quote.Origin.BidExchangeCode.Should().Be(bidVenue);
        quote.Origin.AskExchangeCode.Should().Be(askVenue);
    }

    [Fact]
    public void AnInconsistentIexParticipant_IsPreservedWithoutConfirmingAVenue()
    {
        var raw = StockPrint("ALPACA", "N", "iex", "A", " ");
        var result = _canonicalizer.Canonicalize(raw);
        result.CanonicalVenue.Should().BeNull();
        var trade = (Trade)result.Payload;
        trade.Venue.Should().Be("N");
        trade.Origin!.Feed.Should().Be("iex");
        trade.NativeIdentity().Should().Be(((Trade)raw.Payload).NativeIdentity());
    }

    [Theory]
    [InlineData("A")]
    [InlineData("C")]
    public void NasdaqPsx_UsesTheEquitiesSegmentWithoutRewritingTheMassiveReference(string tape)
    {
        var raw = StockPrint("ALPACA", "X", "sip", tape, "I");
        _canonicalizer.Canonicalize(raw).CanonicalVenue.Should().Be("XPSX");
        var polygon = StockPrint("POLYGON", "17", "stocks:live", "3", "37");
        _canonicalizer.Canonicalize(polygon).CanonicalVenue.Should().Be("XPHL");
    }

    [Fact]
    public void RollingFlow_CannotBeAssignedToTheLastPrintVenue()
    {
        var at = new DateTimeOffset(2026, 12, 30, 15, 0, 0, TimeSpan.Zero);
        var stats = new OrderFlowStatistics(at, "SPY", 0, 0, 200, 25m, 0, 2, 12, "ALPACA", "V");
        var result = _canonicalizer.Canonicalize(MarketEvent.OrderFlow(at, stats.Symbol, stats, "ALPACA"));
        result.CanonicalVenue.Should().BeNull();
        result.Payload.Should().BeSameAs(stats);
    }

    [Theory]
    [InlineData("ALPACA", "opra", "V", "I")]
    [InlineData("ALPACA", "indicative", "Q", "H")]
    [InlineData("ALPACA", "us", "P", "F")]
    [InlineData("POLYGON", "options:live", "12", "37")]
    [InlineData("POLYGON", "crypto:delayed", "1", "0")]
    public void AnotherMarket_CannotInheritTheStockCodebook(string provider, string feed, string venue, string code)
    {
        var raw = StockPrint(provider, venue, feed, null, code);
        var result = _canonicalizer.Canonicalize(raw);
        result.CanonicalVenue.Should().BeNull();
        var trade = (Trade)result.Payload;
        trade.CanonicalConditions.Should().BeNull();
        trade.RawConditions.Should().Equal(code);
    }

    [Fact]
    public void LegacyEnrichedTrade_KeptVerbatimWhileRawPrintReceivesCurrentMapping()
    {
        var raw = StockPrint("ALPACA", "V", "iex", "C", "I");
        var old = raw with
        {
            CanonicalVenue = "XNAS",
            CanonicalizationVersion = 1,
            Payload = ((Trade)raw.Payload) with { CanonicalConditions = [CanonicalTradeCondition.Intermarket_Sweep] }
        };
        _canonicalizer.Canonicalize(old).Should().BeSameAs(old);
        var revised = _canonicalizer.Canonicalize(raw);
        revised.CanonicalVenue.Should().Be("IEXG");
        ((Trade)revised.Payload).CanonicalConditions.Should().Equal(CanonicalTradeCondition.OddLot);
        revised.CanonicalizationVersion.Should().Be(4);
        old.CanonicalVenue.Should().Be("XNAS");
        ((Trade)old.Payload).CanonicalConditions.Should().Equal(CanonicalTradeCondition.Intermarket_Sweep);
    }
}
