using System.Globalization;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class PolygonOptionsChainProviderTests
{
    [Fact]
    public async Task GetChainSnapshotAsync_PageAndDailyEvidence_DoNotSubstituteForTrade()
    {
        using var timeout = Deadline();
        var first = Snapshot();
        first.Remove("last_trade");
        first["day"]!["previous_close"] = 4.50m;
        var pages = new Queue<string>([
            Page([Reference(), Reference(105m)]),
            WithId(Page([first], SnapshotPath + "?cursor=second"), "snapshot-1"),
            WithId(Page([Snapshot(105m)]), "snapshot-2")
        ]);
        using var handler = new Handler((_, _) => Json(pages.Dequeue()));
        using var http = new HttpClient(handler);

        var chain = await Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);
        var calls = chain!.Calls.OrderBy(quote => quote.Contract.Strike).ToArray();
        calls.Select(quote => quote.Observation!.RequestId).Should().Equal("snapshot-1", "snapshot-2");
        calls[0].LastPrice.Should().BeNull();
        calls[0].Observation!.DailyClose.Should().Be(4.75m);
        calls[0].Observation!.PreviousClose.Should().Be(4.50m);
        calls[1].Observation!.PreviousClose.Should().BeNull();
        calls[1].LastPrice.Should().Be(4.95m);

        static string WithId(string json, string id)
        {
            var page = JsonNode.Parse(json)!.AsObject();
            page["request_id"] = id;
            return page.ToJsonString();
        }
    }

    [Theory]
    [InlineData("ar-SA")]
    [InlineData("th-TH")]
    public async Task GetOptionQuoteAsync_WithoutNativeSymbol_UsesGregorianIdentityAcrossCultures(string culture)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            using var timeout = Deadline();
            using var handler = Market(Reference(), Snapshot(), single: true);
            using var http = new HttpClient(handler);
            var contract = new OptionContractSpec("ACME", 100m, Expiry, OptionRight.Call);

            var quote = await Create(http).GetOptionQuoteAsync(contract, timeout.Token);

            quote!.Symbol.Should().Be("O:ACME261218C00100000");
            Uri.UnescapeDataString(handler.Requests[0].AbsolutePath).Should()
                .Be(ReferencePath + "/O:ACME261218C00100000");
            Uri.UnescapeDataString(handler.Requests[1].AbsolutePath).Should()
                .Be(SnapshotPath + "/O:ACME261218C00100000");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public async Task GetChainSnapshotAsync_IndependentDelayedUnderlying_RetainsSourceTimesAndFreshness()
    {
        using var timeout = Deadline();
        using var handler = Market(Reference(), Snapshot());
        using var http = new HttpClient(handler);

        var chain = await Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        var quote = chain!.Calls.Should().ContainSingle().Subject;
        quote.Timestamp.Should().Be(SourceTime(QuoteNanoseconds));
        chain.Timestamp.Should().Be(quote.Timestamp);
        quote.Timestamp.Should().NotBe(ReceiptTime);
        quote.Observation!.ReceiptTimestamp.Should().Be(ReceiptTime);
        quote.Observation.Quote.SourceTimestamp.Should().Be(quote.Timestamp);
        quote.Observation.Quote.TimestampNanoseconds.Should().Be(QuoteNanoseconds,
            "the original nanoseconds must survive DateTimeOffset's 100-nanosecond precision");
        quote.Observation.Quote.Timeframe.Should().Be("REAL-TIME");
        quote.Observation.Underlying.SourceTimestamp.Should().Be(SourceTime(UnderlyingNanoseconds));
        quote.Observation.Underlying.TimestampNanoseconds.Should().Be(UnderlyingNanoseconds);
        quote.Observation.Underlying.Timeframe.Should().Be("DELAYED");
        quote.Observation.IsDelayed.Should().BeTrue();
        quote.Observation.Provenance.ProviderId.Should().Be("polygon");
        quote.Observation.Provenance.EntitlementLabel.Should().NotContain("live-verified");
        chain.Observation!.ReceiptTimestamp.Should().Be(ReceiptTime);
        quote.LastPrice.Should().Be(4.95m, "last_trade.price is distinct from the session close of 4.75");
        quote.Observation.Trade!.SourceTimestamp.Should().Be(SourceTime(TradeNanoseconds));
    }

    [Fact]
    public async Task GetChainSnapshotAsync_MissingOptionalMeasurements_RemainNullRatherThanZero()
    {
        using var timeout = Deadline();
        var snapshot = Snapshot();
        snapshot.Remove("last_trade");
        snapshot["day"]!.AsObject().Remove("volume");
        using var handler = Market(Reference(), snapshot);
        using var http = new HttpClient(handler);

        var chain = await Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        var quote = chain!.Calls.Single();
        quote.LastPrice.Should().BeNull("a day close is not an observed last trade");
        quote.Volume.Should().BeNull();
        quote.OpenInterest.Should().BeNull();
        quote.ImpliedVolatility.Should().BeNull();
        quote.Delta.Should().BeNull();
        quote.Gamma.Should().BeNull();
        quote.Theta.Should().BeNull();
        quote.Vega.Should().BeNull();
    }

    [Fact]
    public async Task GetChainSnapshotAsync_ExplicitZeroQuoteAndVolume_RemainObservedZero()
    {
        using var timeout = Deadline();
        var snapshot = Snapshot();
        snapshot["last_quote"]!["bid"] = 0m;
        snapshot["last_quote"]!["ask"] = 0m;
        snapshot["last_quote"]!["bid_size"] = 0;
        snapshot["last_quote"]!["ask_size"] = 0;
        snapshot["open_interest"] = 0;
        snapshot.Remove("last_trade");
        using var handler = Market(Reference(), snapshot);
        using var http = new HttpClient(handler);

        var chain = await Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        var quote = chain!.Calls.Single();
        quote.BidPrice.Should().Be(0m);
        quote.AskPrice.Should().Be(0m);
        quote.BidSize.Should().Be(0);
        quote.AskSize.Should().Be(0);
        quote.Volume.Should().Be(0);
        quote.OpenInterest.Should().Be(0);
        quote.LastPrice.Should().BeNull();
        quote.MidPrice.Should().BeNull();
        quote.UnderlyingPrice.Should().Be(101m);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("null")]
    [InlineData("zero")]
    [InlineData("negative")]
    public async Task GetChainSnapshotAsync_MissingOrInvalidUnderlyingPrice_ThrowsInsteadOfInventingOneDollar(string shape)
    {
        using var timeout = Deadline();
        var snapshot = Snapshot();
        var underlying = snapshot["underlying_asset"]!.AsObject();
        if (shape == "missing")
            underlying.Remove("price");
        else
            underlying["price"] = shape == "null" ? null : JsonValue.Create(shape == "zero" ? 0m : -1m);
        using var handler = Market(Reference(), snapshot);
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        (await fetch.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome
            .Should().Be(OptionsDataOutcome.Incomplete);
    }

    [Theory]
    [InlineData("bid")]
    [InlineData("ask")]
    [InlineData("bid_size")]
    [InlineData("ask_size")]
    [InlineData("last_updated")]
    public async Task GetChainSnapshotAsync_MissingRequiredQuoteObservation_CannotBecomeZeroOrReceiptTime(string field)
    {
        using var timeout = Deadline();
        var snapshot = Snapshot();
        snapshot["last_quote"]!.AsObject().Remove(field);
        using var handler = Market(Reference(), snapshot);
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        await fetch.Should().ThrowAsync<OptionsDataUnavailableException>();
    }

    [Theory]
    [InlineData("ticker")]
    [InlineData("underlying_ticker")]
    [InlineData("expiration_date")]
    [InlineData("strike_price")]
    [InlineData("contract_type")]
    [InlineData("exercise_style")]
    [InlineData("shares_per_contract")]
    [InlineData("type")]
    [InlineData("underlying_type")]
    public async Task GetChainSnapshotAsync_MissingContractIdentityOrEconomics_HasNoUnsupportedDefault(string field)
    {
        using var timeout = Deadline();
        var reference = Reference();
        reference.Remove(field);
        using var handler = Market(reference, Snapshot());
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        await fetch.Should().ThrowAsync<OptionsDataUnavailableException>();
    }

    [Theory]
    [InlineData("contract_type", "other")]
    [InlineData("exercise_style", "bermudan")]
    [InlineData("exercise_style", "unknown")]
    [InlineData("type", "binary")]
    [InlineData("underlying_type", "kpi")]
    [InlineData("underlying_ticker", "OTHER")]
    [InlineData("expiration_date", "2026-02-30")]
    public async Task GetChainSnapshotAsync_UnsupportedOrMalformedTerms_RefusesMisclassification(string field, string value)
    {
        using var timeout = Deadline();
        var reference = Reference();
        reference[field] = value;
        using var handler = Market(reference, Snapshot());
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        await fetch.Should().ThrowAsync<OptionsDataUnavailableException>();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    [InlineData(100.5)]
    public async Task GetChainSnapshotAsync_InvalidMultiplier_CannotWrapTruncateOrDefault(double multiplier)
    {
        using var timeout = Deadline();
        var reference = Reference();
        reference["shares_per_contract"] = multiplier;
        using var handler = Market(reference, Snapshot());
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        await fetch.Should().ThrowAsync<OptionsDataUnavailableException>();
    }

    [Theory]
    [InlineData("adjusted-root")]
    [InlineData("additional-deliverable")]
    public async Task GetChainSnapshotAsync_AdjustedContract_RefusesUnsupportedStandardContractProjection(string adjustment)
    {
        using var timeout = Deadline();
        var reference = Reference();
        var snapshot = Snapshot();
        if (adjustment == "adjusted-root")
        {
            reference["ticker"] = Ticker(root: "ACME1");
            snapshot["details"]!["ticker"] = Ticker(root: "ACME1");
        }
        else
        {
            reference["additional_underlyings"] = new JsonArray(new JsonObject
            {
                ["type"] = "cash",
                ["amount"] = 12.50m
            });
        }
        using var handler = Market(reference, snapshot);
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        await fetch.Should().ThrowAsync<OptionsDataUnavailableException>();
    }

    [Fact]
    public async Task GetChainSnapshotAsync_ExplicitEuropeanIndexContract_PreservesStyleClassificationAndMultiplier()
    {
        using var timeout = Deadline();
        var reference = Reference();
        var snapshot = Snapshot();
        reference["underlying_type"] = "index";
        reference["exercise_style"] = "european";
        reference["shares_per_contract"] = 10;
        snapshot["details"]!["exercise_style"] = "european";
        snapshot["details"]!["shares_per_contract"] = 10;
        using var handler = Market(reference, snapshot);
        using var http = new HttpClient(handler);

        var chain = await Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        chain!.InstrumentType.Should().Be(InstrumentType.IndexOption);
        var contract = chain.Calls.Single().Contract;
        contract.InstrumentType.Should().Be(InstrumentType.IndexOption);
        contract.Style.Should().Be(OptionStyle.European);
        contract.Multiplier.Should().Be(10);
        contract.OccSymbol.Should().Be(Ticker());
    }

    [Theory]
    [InlineData("native-ticker")]
    [InlineData("expiration")]
    [InlineData("underlying")]
    [InlineData("right")]
    [InlineData("strike")]
    [InlineData("style")]
    [InlineData("multiplier")]
    public async Task GetChainSnapshotAsync_SnapshotContradictsReference_RefusesWholeChain(string mismatch)
    {
        using var timeout = Deadline();
        var snapshot = Snapshot();
        switch (mismatch)
        {
            case "native-ticker":
                snapshot["details"]!["ticker"] = Ticker(105m);
                break;
            case "expiration":
                snapshot["details"]!["expiration_date"] = "2027-01-15";
                break;
            case "underlying":
                snapshot["underlying_asset"]!["ticker"] = "OTHER";
                break;
            case "right":
                snapshot["details"]!["contract_type"] = "put";
                break;
            case "strike":
                snapshot["details"]!["strike_price"] = 105m;
                break;
            case "style":
                snapshot["details"]!["exercise_style"] = "european";
                break;
            case "multiplier":
                snapshot["details"]!["shares_per_contract"] = 10;
                break;
        }
        using var handler = Market(Reference(), snapshot);
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        (await fetch.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome
            .Should().Be(OptionsDataOutcome.Incomplete);
    }

    [Fact]
    public async Task GetChainSnapshotAsync_UnknownFeedAndUnderlyingTime_RemainUnknown()
    {
        using var timeout = Deadline();
        var snapshot = Snapshot();
        snapshot["last_quote"]!.AsObject().Remove("timeframe");
        snapshot["underlying_asset"]!.AsObject().Remove("timeframe");
        snapshot["underlying_asset"]!.AsObject().Remove("last_updated");
        using var handler = Market(Reference(), snapshot);
        using var http = new HttpClient(handler);

        var chain = await Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        var metadata = chain!.Calls.Single().Observation!;
        metadata.Quote.Timeframe.Should().BeNull();
        metadata.Underlying.Timeframe.Should().BeNull();
        metadata.Underlying.SourceTimestamp.Should().BeNull();
        metadata.Underlying.TimestampNanoseconds.Should().BeNull();
    }

    [Fact]
    public async Task GetOptionQuoteAsync_NativeContractSymbol_IsUsedAndReturnedWithSourceEvidence()
    {
        using var timeout = Deadline();
        using var handler = Market(Reference(), Snapshot(), single: true);
        using var http = new HttpClient(handler);
        var contract = new OptionContractSpec("ACME", 100m, Expiry, OptionRight.Call, OccSymbol: Ticker());

        var quote = await Create(http).GetOptionQuoteAsync(contract, timeout.Token);

        quote!.Symbol.Should().Be(Ticker());
        quote.Timestamp.Should().Be(SourceTime(QuoteNanoseconds));
        Uri.UnescapeDataString(handler.Requests.Last().AbsolutePath).Should().Be(SnapshotPath + "/" + Ticker());
        handler.Requests.Last().AbsolutePath.Should().NotContain("%20");
    }

    [Fact]
    public async Task GetOptionQuoteAsync_ReturnedContractMismatch_IsExplicitlyUnavailable()
    {
        using var timeout = Deadline();
        var snapshot = Snapshot();
        snapshot["details"]!["ticker"] = Ticker(105m);
        using var handler = Market(Reference(), snapshot, single: true);
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => FetchAsync(Create(http), "quote", timeout.Token);

        (await fetch.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome
            .Should().Be(OptionsDataOutcome.Unavailable);
    }
}
