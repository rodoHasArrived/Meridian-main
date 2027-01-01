using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Catalog;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.DataIntegration.Canonicalization;
using Meridian.Domain.Events;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.DataIntegration.Canonicalization;

public sealed partial class CanonicalizationGoldenFixtureTests
{
    [Theory]
    [InlineData("sip", "A")]
    [InlineData("sip", "B")]
    [InlineData("sip", "C")]
    [InlineData("delayed_sip", "A")]
    [InlineData("delayed_sip", "B")]
    [InlineData("delayed_sip", "C")]
    public void FinraParticipantCannotBecomeAnExecutionVenue(string feed, string tape)
    {
        var raw = StockPrint("ALPACA", "D", feed, tape, "I");
        var trade = (Trade)raw.Payload;
        var codes = ConditionCodeMapper.LoadFromJson("""{"version":1,"mappings":{"ALPACA":{"I":"OddLot"}}}""");
        var venues = VenueMicMapper.LoadFromJson("""{"version":1,"mappings":{"ALPACA":{"D":"XNAS"}}}""");
        var symbols = Substitute.For<ICanonicalSymbolRegistry>();
        var pinned = new EventCanonicalizer(symbols, codes, venues, 5);
        var earlier = new EventCanonicalizer(symbols, codes, venues, 1);
        earlier.Canonicalize(raw).CanonicalVenue.Should().Be("XNAS");
        pinned.Canonicalize(raw).CanonicalVenue.Should().BeNull();
        _canonicalizer.Canonicalize(raw).CanonicalVenue.Should().BeNull();
        trade.IsOffExchange.Should().BeTrue();
        trade.Origin!.ReportingFacilityCode.Should().BeNull();
        trade.Origin.IsOffExchange.Should().BeNull();

        var historical = new HistoricalTrade(trade.Symbol, trade.Timestamp, "D", trade.Price,
            trade.Size, "10", ["I"], tape, "alpaca")
        { Origin = trade.Origin };
        var stored = new MarketEvent(trade.Timestamp, trade.Symbol, MarketEventType.HistoricalTrade,
            historical, 1, "alpaca");
        var restored = (Trade)RoundTrip(raw).Payload;
        restored.IsOffExchange.Should().BeTrue();
        restored.NativeIdentity().Should().Be(trade.NativeIdentity());
        var copy = (HistoricalTrade)RoundTrip(stored).Payload;
        copy.IsOffExchange.Should().BeTrue();
        copy.Origin!.ReportingFacilityCode.Should().BeNull();

        static MarketEvent RoundTrip(MarketEvent row)
        {
            var codec = MarketDataJsonContext.Default.MarketEvent;
            var json = JsonSerializer.Serialize(row, codec);
            return JsonSerializer.Deserialize(json, codec)!;
        }
    }

    [Theory]
    [InlineData("OTHER", "sip", "C", "D")]
    [InlineData("ALPACA", "iex", "C", "D")]
    [InlineData("ALPACA", "boats", "C", "D")]
    [InlineData("ALPACA", "overnight", "C", "D")]
    [InlineData("ALPACA", "sip", "O", "D")]
    [InlineData("ALPACA", "sip", null, "D")]
    [InlineData("ALPACA", "sip", "C", "V")]
    public void ClassificationRequiresARecognizedConsolidatedParticipant(
        string source, string feed, string? tape, string venue)
    {
        var raw = StockPrint(source, venue, feed, tape, "I");
        var trade = (Trade)raw.Payload;
        trade.IsOffExchange.Should().BeNull();
        var history = new HistoricalTrade(trade.Symbol, trade.Timestamp, venue, trade.Price,
            trade.Size, "10", ["I"], tape, source)
        { Origin = trade.Origin };
        history.IsOffExchange.Should().BeNull();
    }

    [Fact]
    public void PublishedDefaults_MatchEveryReviewedMapping()
    {
        var config = Path.Combine(ResolveRepoRoot(), "config");
        var conditions = CanonicalMappingTables.Conditions();
        var venues = CanonicalMappingTables.Venues();
        conditions.Version.Should().Be(4);
        venues.Version.Should().Be(4);

        using var codes = JsonDocument.Parse(File.ReadAllText(Path.Combine(config, "condition-codes.json")));
        var count = 0;
        foreach (var provider in codes.RootElement.GetProperty("mappings").EnumerateObject())
        {
            foreach (var item in provider.Value.EnumerateObject())
            {
                var condition = conditions.MapSingle(provider.Name, item.Name);
                condition.Should().NotBe(CanonicalTradeCondition.Unknown);
                condition.ToString().Should().Be(item.Value.GetString());
                count++;
            }
        }
        conditions.MappingCount.Should().Be(count);

        using var exchanges = JsonDocument.Parse(File.ReadAllText(Path.Combine(config, "venue-mapping.json")));
        count = 0;
        foreach (var provider in exchanges.RootElement.GetProperty("mappings").EnumerateObject())
        {
            foreach (var item in provider.Value.EnumerateObject())
            {
                venues.TryMapVenue(item.Name, provider.Name).Should().Be(item.Value.GetString());
                count++;
            }
        }
        venues.MappingCount.Should().Be(count);
    }

    [Fact]
    public void ReplayingAnOlderTablePair_PreservesTheProviderLevelRulesForThatStamp()
    {
        var registry = Substitute.For<ICanonicalSymbolRegistry>();
        var codes = ConditionCodeMapper.LoadFromJson("""
            {"version":1,"mappings":{"ALPACA":{"B":"Cash"},"ALPACA:C":{"B":"Bunched"}}}
            """);
        var venues = VenueMicMapper.LoadFromJson("""
            {"version":1,"mappings":{"ALPACA":{"V":"XNAS"}}}
            """);
        var legacy = new EventCanonicalizer(registry, codes, venues, 1);
        var configured = new EventCanonicalizer(registry, codes, venues, 5);
        var stock = StockPrint("ALPACA", "V", "iex", "C", "B");
        var quote = new BboQuotePayload(stock.Timestamp, stock.Symbol, 25m, 1, 26m, 2, null, null, 11)
        {
            Origin = new("iex", QuoteSizeUnit.RoundLots, null, null, null, null, null, null)
            {
                BidExchangeCode = "V",
                AskExchangeCode = "V"
            }
        };
        var raw = new MarketEvent(stock.Timestamp, stock.Symbol, MarketEventType.BboQuote, quote, 11, "ALPACA");
        var historical = legacy.Canonicalize(raw);
        historical.CanonicalizationVersion.Should().Be(1);
        historical.CanonicalVenue.Should().BeNull();
        var print = legacy.Canonicalize(stock);
        print.CanonicalVenue.Should().Be("XNAS");
        ((Trade)print.Payload).CanonicalConditions.Should().Equal(CanonicalTradeCondition.Cash);

        configured.Canonicalize(raw).CanonicalVenue.Should().Be("XNAS");
        ((Trade)configured.Canonicalize(stock).Payload).CanonicalConditions.Should().Equal(CanonicalTradeCondition.Bunched);
        configured.Canonicalize(historical).Should().BeSameAs(historical);
    }

    [Fact]
    public void FileOverrides_ApplyOnlyTheirOwnMappingsAndHonorTheHighestVersion()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var codes = Path.Combine(root.FullName, "rules.json");
            var mics = Path.Combine(root.FullName, "participants.json");
            File.WriteAllText(codes, """
                {"version":7, "mappings":{"ALPACA":{"B":"Cash"}, "ALPACA:C":{"B":"Bunched"}}}
                """);
            File.WriteAllText(mics, """
                {"version":9, "mappings":{"ALPACA":{"V":"TEST"}}}
                """);

            var registry = Substitute.For<ICanonicalSymbolRegistry>();
            var conditions = CanonicalMappingTables.Conditions(codes);
            var venues = CanonicalMappingTables.Venues(mics);
            var pinned = new EventCanonicalizer(registry, conditions, venues);
            var raw = StockPrint("ALPACA", "V", "sip", "A", "I", "B");
            var enriched = pinned.Canonicalize(raw);

            enriched.CanonicalizationVersion.Should().Be(9);
            enriched.CanonicalVenue.Should().Be("TEST");
            ((Trade)enriched.Payload).CanonicalConditions.Should().Equal(
                CanonicalTradeCondition.Unknown, CanonicalTradeCondition.Cash);
            conditions.MapConditions("ALPACA", ["B"], "C").Canonical.Should().Equal(CanonicalTradeCondition.Bunched);
            new EventCanonicalizer(registry, conditions, CanonicalMappingTables.Venues()).Version.Should().Be(7);
            new EventCanonicalizer(registry, conditions, venues, 10).Canonicalize(raw).CanonicalizationVersion.Should().Be(10);
            _canonicalizer.Canonicalize(enriched).Should().BeSameAs(enriched);
            _canonicalizer.Canonicalize(raw).CanonicalVenue.Should().Be("IEXG");

            File.Delete(mics);
            File.Delete(codes);
            FluentActions.Invoking(() => CanonicalMappingTables.Conditions(codes)).Should().Throw<FileNotFoundException>();
            FluentActions.Invoking(() => CanonicalMappingTables.Venues(mics)).Should().Throw<FileNotFoundException>();
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public void AStaleOrAlteredTable_CannotMasqueradeAsThePublishedPair()
    {
        var registry = Substitute.For<ICanonicalSymbolRegistry>();
        var current = CanonicalMappingTables.Conditions();
        var venues = CanonicalMappingTables.Venues();
        var old = ConditionCodeMapper.LoadFromJson("""
            {"version":1,"mappings":{"ALPACA":{"H":"Halted"},"POLYGON":{"52":"Halted"}}}
            """);
        var altered = VenueMicMapper.LoadFromJson("""{"version":4,"mappings":{"ALPACA":{"V":"XNAS"}}}""");
        var earlier = VenueMicMapper.LoadFromJson("""{"version":3,"mappings":{"ALPACA":{"V":"XNAS"}}}""");
        FluentActions.Invoking(() => new EventCanonicalizer(registry, old, venues))
            .Should().Throw<InvalidDataException>();
        FluentActions.Invoking(() => new EventCanonicalizer(registry, old, earlier))
            .Should().Throw<InvalidDataException>();
        FluentActions.Invoking(() => new EventCanonicalizer(registry, current, altered))
            .Should().Throw<InvalidDataException>();
        var pinned = new EventCanonicalizer(registry, old, venues, 5);
        var raw = StockPrint("ALPACA", "V", "iex", "C", "H");
        var result = pinned.Canonicalize(raw);
        result.CanonicalizationVersion.Should().Be(5);
        ((Trade)result.Payload).CanonicalConditions.Should().Equal(CanonicalTradeCondition.Halted);
        var corrected = _canonicalizer.Canonicalize(raw);
        corrected.CanonicalizationVersion.Should().Be(4);
        ((Trade)corrected.Payload).CanonicalConditions.Should().Equal(CanonicalTradeCondition.PriceVariation);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"version\":0}")]
    [InlineData("{\"version\":-1}")]
    public void UnversionedOverrides_CannotReuseThePublishedStamp(string json)
    {
        var registry = Substitute.For<ICanonicalSymbolRegistry>();
        var conditions = ConditionCodeMapper.LoadFromJson(json);
        var venues = VenueMicMapper.LoadFromJson(json);
        FluentActions.Invoking(() => new EventCanonicalizer(registry, conditions, CanonicalMappingTables.Venues()))
            .Should().Throw<InvalidDataException>();
        FluentActions.Invoking(() => new EventCanonicalizer(registry, CanonicalMappingTables.Conditions(), venues))
            .Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void InvalidVersions_CannotMarkAnEnrichedEventAsRaw()
    {
        var registry = Substitute.For<ICanonicalSymbolRegistry>();
        var conditions = CanonicalMappingTables.Conditions();
        var venues = CanonicalMappingTables.Venues();
        var oversized = VenueMicMapper.LoadFromJson("""{"version":256,"mappings":{}}""");
        FluentActions.Invoking(() => new EventCanonicalizer(registry, conditions, venues, 0))
            .Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => new EventCanonicalizer(registry, conditions, oversized))
            .Should().Throw<OverflowException>();
    }

    [Theory]
    [InlineData("stocks:live", "exchange", "XASE", null, "XASE")]
    [InlineData("stocks:rest", "TRF", "FINY", null, null)]
    [InlineData("stocks:delayed", "exchange", "XNAS", 201, null)]
    [InlineData("stocks:live", null, null, null, null)]
    public void RetainedReference_OutranksAnApparentNasdaqCode(
        string feed, string? type, string? mic, int? reportingFacility, string? expected)
    {
        var row = StockPrint("POLYGON", "12", feed, "3", "37", "14");
        var original = (Trade)row.Payload;
        var reference = new ExchangeReference(1, "stocks", null, mic, null, type, "retained");
        var trade = original with
        {
            Origin = original.Origin! with { Exchange = reference, ReportingFacilityId = reportingFacility }
        };
        var result = _canonicalizer.Canonicalize(row with { Payload = trade });
        result.CanonicalVenue.Should().Be(expected);
        var enriched = (Trade)result.Payload;
        enriched.Origin.Should().BeSameAs(trade.Origin);
        enriched.CanonicalConditions.Should().Equal(CanonicalTradeCondition.OddLot, CanonicalTradeCondition.Intermarket_Sweep);
    }

    [Fact]
    public void Quote_WithdrawnSideAndReportingFacilitiesCannotSupplyAVenue()
    {
        var at = new DateTimeOffset(2026, 12, 30, 14, 31, 0, TimeSpan.Zero);
        var venue = new ExchangeReference(1, "stocks", "NYSE American", "XASE", "XNYS", "exchange", "ref1");
        var origin = new QuoteOrigin("stocks:live", QuoteSizeUnit.Shares, venue, venue, at, null, null, 1);
        var quote = new BboQuotePayload(at, "SPY", 24.80m, 300, 25.20m, 100, 25m, 0.40m, 1)
        {
            Origin = origin
        };

        string? Canonical(BboQuotePayload update) =>
            _canonicalizer.Canonicalize(MarketEvent.BboQuote(at, "SPY", update, "POLYGON")).CanonicalVenue;

        Canonical(quote).Should().Be("XASE");
        Canonical(quote with { AskPrice = 0, AskSize = 0 }).Should().BeNull();
        Canonical(quote with { Origin = origin with { AskExchange = null } }).Should().BeNull();
        var facility = venue with { Id = 4, Type = "TRF", Mic = "FINY" };
        Canonical(quote with { Origin = origin with { BidExchange = facility, AskExchange = facility } }).Should().BeNull();
        Canonical(quote).Should().Be("XASE");
    }
}
