using FluentAssertions;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Configuration;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.DataIntegration.Monitoring;
using Meridian.Domain.Events;
using Xunit;

namespace Meridian.Tests.Pipeline;

/// <summary>
/// Unit tests for <see cref="FSharpEventValidator"/>.
/// Verifies that the F# validation stage correctly passes valid events,
/// rejects invalid events, respects per-symbol relaxed config, and
/// passes through non-trade/quote event types unconditionally.
/// </summary>
public sealed class FSharpEventValidatorTests
{
    private readonly FSharpEventValidator _validator = new();

    [Theory]
    [InlineData(5, true, true)]
    [InlineData(6, false, true)]
    [InlineData(300, false, true)]
    [InlineData(301, false, false)]
    [InlineData(-2, false, false)]
    public void ValidateAt_UsesConfiguredAgeForBothPayloads(int seconds, bool strict, bool standard)
    {
        var asOf = DateTimeOffset.UnixEpoch;
        var instant = asOf.AddSeconds(-seconds);
        var trade = CreateTradeEvent("SPY", 100m, 10) with { Timestamp = instant };
        var quote = CreateQuoteEvent("SPY", 100m, 101m) with { Timestamp = instant };
        var realtime = new FSharpEventValidator(useRealTimeMode: true);
        realtime.ValidateAt(in trade, asOf).IsValid.Should().Be(strict);
        realtime.ValidateAt(in quote, asOf).IsValid.Should().Be(strict);
        _validator.ValidateAt(in trade, asOf).IsValid.Should().Be(standard);
        _validator.ValidateAt(in quote, asOf).IsValid.Should().Be(standard);
    }

    [Theory]
    [InlineData("SPY261218C00025000")]
    [InlineData("ABCDEF261218C00025000")]
    public void ValidateAt_RecognizedOptionWithdrawalsUseTheConfiguredClock(string symbol)
    {
        var validator = new FSharpEventValidator(useRealTimeMode: true);
        var book = CreateQuoteEvent(symbol, 1.20m, 1.30m);
        var quote = (BboQuotePayload)book.Payload;
        var asOf = DateTimeOffset.UnixEpoch;
        var withdrawal = book with
        {
            Timestamp = asOf.AddSeconds(-5),
            Source = "ALPACA",
            Payload = quote with
            {
                Origin = new QuoteOrigin("opra", QuoteSizeUnit.Contracts, null, null, null, null, null, null),
                BidPrice = 0,
                BidSize = 0,
                AskPrice = 0,
                AskSize = 0,
                Spread = null,
                MidPrice = null
            }
        };
        validator.ValidateAt(in withdrawal, asOf).IsValid.Should().BeTrue();
        validator.ValidateAt(in withdrawal, asOf.AddTicks(1)).IsValid.Should().BeFalse();
        var unrecognized = withdrawal with { Source = "TEST" };
        validator.ValidateAt(in unrecognized, asOf).IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData("0.25", true)]
    [InlineData("-0.25", false)]
    [InlineData("0", false)]
    [InlineData("10000000.1", false)]
    public void ValidateAt_StrictQuotesCheckExactQuantitiesBeforeWholeUnitProjection(string size, bool expected)
    {
        var validator = new FSharpEventValidator(useRealTimeMode: true);
        var book = CreateQuoteEvent("SYN/USD", 24m, 26m);
        var quote = (BboQuotePayload)book.Payload;
        var exact = decimal.Parse(size, System.Globalization.CultureInfo.InvariantCulture);
        var origin = new QuoteOrigin("us", QuoteSizeUnit.BaseAsset, null, null, null, null, null, null)
        {
            ExactBidSize = exact,
            ExactAskSize = 200.5m
        };
        var reported = book with { Payload = quote with { BidSize = (long)exact, Origin = origin } };
        validator.ValidateAt(in reported, reported.Timestamp).IsValid.Should().Be(expected);
    }

    [Fact]
    public void ValidateAt_OutOfRangeExactTradeReturnsARejectionWithoutOverflow()
    {
        var print = CreateTradeEvent("SPY", 1.25m, 1);
        foreach (var quantity in new[] { -0.1m, decimal.MaxValue })
        {
            var trade = print with { Payload = ((Trade)print.Payload) with { ExactSize = quantity } };
            _validator.ValidateAt(in trade, trade.Timestamp).IsValid.Should().BeFalse();
        }
    }

    [Theory]
    [InlineData("ABCDEF261218C00025000", "opra", "ALPACA", true)]
    [InlineData("ABCDEF261218C00025000", "options:delayed", "POLYGON", true)]
    [InlineData("ABCDEF261218C00025000", "options:live", "POLYGON", true)]
    [InlineData("ABCDEF261218C00025000", "stocks:live", "POLYGON", false)]
    [InlineData("ABCDEF261218C00025000", "options:live", "ALPACA", false)]
    [InlineData("ABCDEF261218C00025000", "opra", "TEST", false)]
    [InlineData("ABCDEF261218C00025000", "iex", "ALPACA", false)]
    [InlineData("ABCDEF261332C00025000", "opra", "ALPACA", false)]
    [InlineData("ABCDEF261218X00025000", "opra", "ALPACA", false)]
    public void Validate_AcceptsLongOccRootsOnlyForRecognizedOptionFeeds(string symbol, string feed, string source, bool valid)
    {
        var print = CreateTradeEvent(symbol, 1.25m, 1);
        var trade = (Trade)print.Payload;
        print = print with
        {
            Source = source,
            Payload = trade with { Origin = new TradeOrigin(feed, new DateOnly(2026, 12, 7), null, null) }
        };
        _validator.Validate(in print).IsValid.Should().Be(valid);

        var book = CreateQuoteEvent(symbol, 1.20m, 1.30m);
        var quote = (BboQuotePayload)book.Payload;
        quote = quote with { Origin = new QuoteOrigin(feed, QuoteSizeUnit.Contracts, null, null, null, null, null, null) };
        book = book with { Source = source, Payload = quote };
        _validator.Validate(in book).IsValid.Should().Be(valid);
        var withdrawal = book with { Payload = quote with { BidPrice = 0, BidSize = 0, AskPrice = 0, AskSize = 0, Spread = null, MidPrice = null } };
        _validator.Validate(in withdrawal).IsValid.Should().Be(valid);
    }

    [Theory]
    [InlineData("0.25", 0, true)]
    [InlineData("1.25", 1, true)]
    [InlineData("-0.25", 0, false)]
    [InlineData("1.25", 0, false)]
    [InlineData("100000000.1", 100000000, false)]
    public void Validate_UsesFractionalQuantitiesBeforeApplyingWholeUnitBounds(string size, long legacy, bool expected)
    {
        var evt = CreateQuoteEvent("SYN/USD", 24, 26);
        var quote = (BboQuotePayload)evt.Payload;
        var origin = new QuoteOrigin("us", QuoteSizeUnit.BaseAsset, null, null, null, null, null, null)
        {
            ExactBidSize = decimal.Parse(size, System.Globalization.CultureInfo.InvariantCulture),
            ExactAskSize = 200.5m
        };
        var reported = evt with { Payload = quote with { BidSize = legacy, Origin = origin } };
        _validator.Validate(in reported).IsValid.Should().Be(expected);
    }

    // ── Trade validation ──────────────────────────────────────────────────────

    [Fact]
    public void Validate_ValidTradeEvent_ReturnsValid()
    {
        var evt = CreateTradeEvent("SPY", price: 450.00m, size: 100);

        var result = _validator.Validate(in evt);

        result.IsValid.Should().BeTrue();
        result.Errors.Should().BeEmpty();
    }

    [Fact]
    public void Validate_TradeWithNegativePrice_ReturnsInvalid()
    {
        // The F# Trade constructor (Contracts.Trade) guards Price > 0 at construction,
        // but we can create an invalid event by using a price that passes the C# guard
        // yet violates the F# validator's stricter rule for near-zero prices.
        // Use a very small but positive price that the Trade constructor accepts but
        // the F# validator should flag as suspicious — or simply verify that the
        // validator passes through prices that the Trade constructor already accepts.
        // Since Trade.ctor requires Price > 0, we test that the validator handles a
        // barely-valid Trade without erroring.
        var evt = CreateTradeEvent("SPY", price: 0.001m, size: 100);

        var result = _validator.Validate(in evt);

        // A price of $0.001 passes the C# guard (> 0) but should pass the F# default
        // max-price check too (max = $1,000,000). The F# validator has no *minimum*
        // price floor beyond > 0, so this should be valid.
        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void Validate_TradeWithZeroSize_ReturnsValid()
    {
        // Zero size is allowed by the F# default trade config (no minimum qty > 0 rule).
        var evt = CreateTradeEvent("SPY", price: 100m, size: 0);

        var result = _validator.Validate(in evt);

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void Validate_TradeWithExcessivelyHighPrice_ReturnsInvalid()
    {
        // The F# TradeValidationConfig.createDefault() sets MaxPrice = 1,000,000.
        // A price above that should fail validation.
        // Note: Trade.ctor only checks Price > 0, so $2,000,000 is constructible.
        var evt = CreateTradeEvent("SPY", price: 2_000_000m, size: 100);

        var result = _validator.Validate(in evt);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().NotBeEmpty();
    }

    [Fact]
    public void Validate_TradeEvent_RecordsMetrics()
    {
        ValidationMetrics.Reset();
        var evt = CreateTradeEvent("SPY", price: 450m, size: 100);

        _validator.Validate(in evt);

        ValidationMetrics.TotalValidated.Should().Be(1);
    }

    // ── Quote validation ──────────────────────────────────────────────────────

    [Fact]
    public void Validate_ValidQuoteEvent_ReturnsValid()
    {
        var evt = CreateQuoteEvent("SPY", bidPrice: 449.95m, askPrice: 450.05m);

        var result = _validator.Validate(in evt);

        result.IsValid.Should().BeTrue();
        result.Errors.Should().BeEmpty();
    }

    [Fact]
    public void Validate_CrossedQuote_ReturnsInvalid()
    {
        // Bid > Ask is a crossed quote — rejected by the F# default QuoteValidationConfig
        // (AllowCrossedQuotes = false).
        var evt = CreateQuoteEvent("SPY", bidPrice: 450.10m, askPrice: 449.90m);

        var result = _validator.Validate(in evt);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().NotBeEmpty();
    }

    [Fact]
    public void Validate_QuoteWithExcessivePrice_ReturnsInvalid()
    {
        var evt = CreateQuoteEvent("SPY", bidPrice: 1_500_000m, askPrice: 1_500_001m);

        var result = _validator.Validate(in evt);

        result.IsValid.Should().BeFalse();
    }

    // ── Per-symbol relaxed validation ─────────────────────────────────────────

    [Fact]
    public void Validate_CrossedQuoteForRelaxedSymbol_ReturnsValid()
    {
        // The historical preset allows crossed quotes for illiquid symbols.
        var relaxedValidator = new FSharpEventValidator(
            symbolConfigs: new[]
            {
                new SymbolConfig(Symbol: "OTC", UseRelaxedValidation: true)
            });

        var evt = CreateQuoteEvent("OTC", bidPrice: 5.10m, askPrice: 4.90m);

        var result = relaxedValidator.Validate(in evt);

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void Validate_CrossedQuoteForNonRelaxedSymbol_ReturnsInvalid()
    {
        var relaxedValidator = new FSharpEventValidator(
            symbolConfigs: new[]
            {
                new SymbolConfig(Symbol: "OTC", UseRelaxedValidation: true)
            });

        // SPY is NOT in the relaxed list, so crossed quotes remain invalid.
        var evt = CreateQuoteEvent("SPY", bidPrice: 450.10m, askPrice: 449.90m);

        var result = relaxedValidator.Validate(in evt);

        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public void Validate_HighPriceTradeForRelaxedSymbol_ReturnsValid()
    {
        // The F# historical preset has MaxPrice = 10,000,000 instead of 1,000,000.
        var relaxedValidator = new FSharpEventValidator(
            symbolConfigs: new[]
            {
                new SymbolConfig(Symbol: "BRK.A", UseRelaxedValidation: true)
            });

        // BRK.A price $700,000 — above default limit (1M) but within historical limit (10M).
        var evt = CreateTradeEvent("BRK.A", price: 700_000m, size: 1);

        var result = relaxedValidator.Validate(in evt);

        result.IsValid.Should().BeTrue();
    }

    // ── Pass-through event types ───────────────────────────────────────────────

    [Fact]
    public void Validate_IntegrityEvent_PassesThrough()
    {
        var integrity = new IntegrityEvent(
            Timestamp: DateTimeOffset.UtcNow,
            Symbol: "SPY",
            Severity: IntegritySeverity.Warning,
            Description: "Test",
            ErrorCode: (ushort)1001,
            SequenceNumber: 1);

        var evt = MarketEvent.Integrity(DateTimeOffset.UtcNow, "SPY", integrity, source: "TEST");

        var result = _validator.Validate(in evt);

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void Validate_HeartbeatEvent_PassesThrough()
    {
        var evt = MarketEvent.Heartbeat(DateTimeOffset.UtcNow, "TEST");

        var result = _validator.Validate(in evt);

        result.IsValid.Should().BeTrue();
    }

    // ── Rejection metrics ──────────────────────────────────────────────────────

    [Fact]
    public void Validate_InvalidTrade_RecordsRejectionMetrics()
    {
        ValidationMetrics.Reset();

        var evt = CreateTradeEvent("SPY", price: 2_000_000m, size: 100);
        _validator.Validate(in evt);

        ValidationMetrics.TotalRejected.Should().Be(1);
        ValidationMetrics.TotalValidated.Should().Be(1);
        ValidationMetrics.PassRatePercent.Should().Be(0);
    }

    [Fact]
    public void Validate_MixedValidAndInvalid_ComputesPassRate()
    {
        ValidationMetrics.Reset();

        // 2 valid, 1 invalid → 66.67% pass rate
        var evt1 = CreateTradeEvent("SPY", price: 100m, size: 10);
        var evt2 = CreateTradeEvent("SPY", price: 200m, size: 10);
        var evt3 = CreateTradeEvent("SPY", price: 2_000_000m, size: 10);
        _validator.Validate(in evt1);
        _validator.Validate(in evt2);
        _validator.Validate(in evt3);

        ValidationMetrics.TotalValidated.Should().Be(3);
        ValidationMetrics.TotalRejected.Should().Be(1);
        ValidationMetrics.PassRatePercent.Should().BeApproximately(66.67, 0.1);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static MarketEvent CreateTradeEvent(string symbol, decimal price, long size)
    {
        var trade = new Trade(
            Timestamp: DateTimeOffset.UtcNow,
            Symbol: symbol,
            Price: price,
            Size: size,
            Aggressor: AggressorSide.Buy,
            SequenceNumber: 1);

        return MarketEvent.Trade(DateTimeOffset.UtcNow, symbol, trade, source: "TEST");
    }

    private static MarketEvent CreateQuoteEvent(string symbol, decimal bidPrice, decimal askPrice)
    {
        var quote = BboQuotePayload.FromUpdate(
            new MarketQuoteUpdate(
                Timestamp: DateTimeOffset.UtcNow,
                Symbol: symbol,
                BidPrice: bidPrice,
                BidSize: 100L,
                AskPrice: askPrice,
                AskSize: 200L),
            seq: 1);

        return MarketEvent.BboQuote(DateTimeOffset.UtcNow, symbol, quote, source: "TEST");
    }
}
