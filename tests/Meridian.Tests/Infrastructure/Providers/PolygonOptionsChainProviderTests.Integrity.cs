using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Core.Serialization;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Polygon;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class PolygonOptionsChainProviderTests
{
    [Fact]
    public async Task MarketDataJsonContext_ObservationRoundTrip_PreservesNanosecondsFreshnessAndMissingValues()
    {
        using var timeout = Deadline();
        var snapshot = Snapshot();
        snapshot.Remove("last_trade");
        snapshot["day"]!.AsObject().Remove("volume");
        using var handler = Market(Reference(), snapshot);
        using var http = new HttpClient(handler);
        var chain = await Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        var payload = JsonSerializer.Serialize(chain, MarketDataJsonContext.Default.OptionChainSnapshot);
        var restored = JsonSerializer.Deserialize(payload, MarketDataJsonContext.Default.OptionChainSnapshot)!;
        var quotePayload = JsonSerializer.Serialize(chain!.Calls.Single(), MarketDataJsonContext.Default.OptionQuote);
        var restoredQuote = JsonSerializer.Deserialize(quotePayload, MarketDataJsonContext.Default.OptionQuote)!;

        restored.Observation!.ReferencePages.Should().Be(1);
        restored.Observation.SnapshotPages.Should().Be(1);
        restored.Observation.ReceiptTimestamp.Should().Be(ReceiptTime);
        foreach (var quote in new[] { restored.Calls.Single(), restoredQuote })
        {
            quote.Timestamp.Should().Be(SourceTime(QuoteNanoseconds));
            quote.Observation!.Quote.TimestampNanoseconds.Should().Be(QuoteNanoseconds);
            quote.Observation.Underlying.TimestampNanoseconds.Should().Be(UnderlyingNanoseconds);
            quote.Observation.Underlying.Timeframe.Should().Be("DELAYED");
            quote.Observation.IsDelayed.Should().BeTrue();
            quote.LastPrice.Should().BeNull();
            quote.Volume.Should().BeNull();
            quote.OpenInterest.Should().BeNull();
        }

        // Existing persisted objects have no observation property; adding source evidence must
        // preserve their decode compatibility and leave the evidence explicitly absent.
        var legacy = JsonNode.Parse(payload)!.AsObject();
        legacy.Remove("observation");
        foreach (var quote in legacy["calls"]!.AsArray())
            quote!.AsObject().Remove("observation");
        var oldChain = JsonSerializer.Deserialize(legacy.ToJsonString(), MarketDataJsonContext.Default.OptionChainSnapshot)!;
        oldChain.Observation.Should().BeNull();
        oldChain.Calls.Single().Observation.Should().BeNull();
    }

    [Theory]
    [InlineData("details")]
    [InlineData("ticker")]
    [InlineData("underlying-identity")]
    public async Task GetChainSnapshotAsync_MissingNativeIdentity_RefusesUnnamedOrMisboundObservation(string missing)
    {
        using var timeout = Deadline();
        var snapshot = Snapshot();
        if (missing == "details")
            snapshot.Remove("details");
        else if (missing == "ticker")
            snapshot["details"]!.AsObject().Remove("ticker");
        else
            snapshot["underlying_asset"]!.AsObject().Remove("ticker");
        using var handler = Market(Reference(), snapshot);
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        (await fetch.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome
            .Should().Be(OptionsDataOutcome.Incomplete);
    }

    [Fact]
    public async Task GetChainSnapshotAsync_MalformedObservationOutsideRequestedStrikeRange_RefusesBeforeFiltering()
    {
        using var timeout = Deadline();
        var outsideRange = Snapshot(300m);
        outsideRange["underlying_asset"]!.AsObject().Remove("price");
        using var handler = new Handler((request, _) => Json(request.RequestUri!.AbsolutePath == ReferencePath
            ? Page([Reference(), Reference(300m)]) : Page([Snapshot(), outsideRange])));
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, strikeRange: 0, ct: timeout.Token);

        (await fetch.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome
            .Should().Be(OptionsDataOutcome.Incomplete);
    }

    [Fact]
    public async Task GetChainSnapshotAsync_ReferenceContractMissingFromSnapshot_IsIncomplete()
    {
        using var timeout = Deadline();
        using var handler = new Handler((request, _) => Json(request.RequestUri!.AbsolutePath == ReferencePath
            ? Page([Reference(), Reference(105m)]) : Page([Snapshot()])));
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        (await fetch.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome
            .Should().Be(OptionsDataOutcome.Incomplete);
    }

    [Fact]
    public async Task GetStrikesAsync_ReturnedExpirationOutsideFilter_IsIncomplete()
    {
        using var timeout = Deadline();
        using var handler = new Handler((_, _) => Json(Page([Reference(expiry: Expiry.AddMonths(1))])));
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => Create(http).GetStrikesAsync("ACME", Expiry, timeout.Token);

        (await fetch.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome
            .Should().Be(OptionsDataOutcome.Incomplete);
    }

    [Fact]
    public async Task GetChainSnapshotAsync_DelayedEnvelopeWithMissingComponentTimeframes_PreservesDelay()
    {
        using var timeout = Deadline();
        var snapshot = Snapshot();
        snapshot["last_quote"]!.AsObject().Remove("timeframe");
        snapshot["underlying_asset"]!.AsObject().Remove("timeframe");
        using var handler = new Handler((request, _) => Json(request.RequestUri!.AbsolutePath == ReferencePath
            ? Page([Reference()]) : Page([snapshot], status: "DELAYED")));
        using var http = new HttpClient(handler);

        var chain = await Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        var observation = chain!.Calls.Single().Observation!;
        observation.Quote.Timeframe.Should().BeNull("the envelope does not report each component's feed");
        observation.Underlying.Timeframe.Should().BeNull();
        observation.ResponseStatus.Should().Be("DELAYED");
        observation.IsDelayed.Should().BeTrue();
    }

    [Fact]
    public async Task GetChainSnapshotAsync_DuplicatePayloadWithChangedEnvelopeStatus_IsIncomplete()
    {
        using var timeout = Deadline();
        var snapshot = Snapshot();
        snapshot["last_quote"]!.AsObject().Remove("timeframe");
        snapshot["underlying_asset"]!.AsObject().Remove("timeframe");
        snapshot.Remove("last_trade");
        var page = 0;
        using var handler = new Handler((request, _) => Json(request.RequestUri!.AbsolutePath == ReferencePath
            ? Page([Reference()])
            : ++page == 1
                ? Page([snapshot], SnapshotPath + "?cursor=second")
                : Page([snapshot], status: "DELAYED")));
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        (await fetch.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome
            .Should().Be(OptionsDataOutcome.Incomplete);
    }

    [Fact]
    public async Task GetChainSnapshotAsync_FilteredOutContractSuppliesLatestUnderlying_RetainsPriceSourceEvidence()
    {
        using var timeout = Deadline();
        var retained = Snapshot();
        retained["underlying_asset"]!["timeframe"] = "REAL-TIME";
        var outsideRange = Snapshot(200m);
        outsideRange["underlying_asset"]!["price"] = 102m;
        outsideRange["underlying_asset"]!["last_updated"] = QuoteNanoseconds;
        using var handler = new Handler((request, _) => Json(request.RequestUri!.AbsolutePath == ReferencePath
            ? Page([Reference(), Reference(200m)]) : Page([retained, outsideRange])));
        using var http = new HttpClient(handler);

        var chain = await Create(http).GetChainSnapshotAsync("ACME", Expiry, strikeRange: 0, ct: timeout.Token);

        chain!.Strikes.Should().Equal(100m);
        chain.Calls.Should().ContainSingle().Which.UnderlyingPrice.Should().Be(101m);
        chain.UnderlyingPrice.Should().Be(102m);
        chain.Observation!.UnderlyingSourceSymbol.Should().Be(Ticker(200m));
        chain.Observation.Underlying!.TimestampNanoseconds.Should().Be(QuoteNanoseconds);
        chain.Observation.Underlying.SourceTimestamp.Should().Be(SourceTime(QuoteNanoseconds));
        chain.Observation.Underlying.Timeframe.Should().Be("DELAYED");
        chain.Calls.Single().Observation!.IsDelayed.Should().BeFalse();
        chain.Observation.Provenance.StaleResponses.Should().Be(1,
            "the selected chain underlying remains delayed after its option quote is filtered out");
    }

    [Fact]
    public async Task GetChainSnapshotAsync_DelayedEnvelopeWithRealtimeComponents_RetainsBothPostures()
    {
        using var timeout = Deadline();
        var snapshot = Snapshot();
        snapshot["underlying_asset"]!["timeframe"] = "REAL-TIME";
        using var handler = new Handler((request, _) => Json(request.RequestUri!.AbsolutePath == ReferencePath
            ? Page([Reference()]) : Page([snapshot], status: "DELAYED")));
        using var http = new HttpClient(handler);

        var chain = await Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        var observation = chain!.Calls.Single().Observation!;
        observation.ResponseStatus.Should().Be("DELAYED");
        observation.Quote.Timeframe.Should().Be("REAL-TIME");
        observation.Underlying.Timeframe.Should().Be("REAL-TIME");
        observation.IsDelayed.Should().BeTrue();
        observation.Provenance.StaleResponses.Should().Be(1);
        observation.Provenance.FeedLabel.Should().Contain("DELAYED");
    }

    [Fact]
    public async Task GetExpirationsAsync_OversizedResponse_IsExplicitlyUnavailable()
    {
        using var timeout = Deadline();
        var body = new string(' ', PolygonOptionsChainProvider.MaxPageBytes + 1) + Page([]);
        using var handler = new Handler((_, _) => Json(body));
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => Create(http).GetExpirationsAsync("ACME", timeout.Token);

        (await fetch.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome
            .Should().Be(OptionsDataOutcome.Unavailable);
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task GetExpirationsAsync_RedirectResponse_IsUnavailableAndDoesNotFollowLocation()
    {
        using var timeout = Deadline();
        using var handler = new Handler((_, _) =>
        {
            var redirect = Json(Page([Reference()]), HttpStatusCode.Redirect);
            redirect.Headers.Location = new Uri("https://untrusted.example/options");
            return redirect;
        });
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => Create(http).GetExpirationsAsync("ACME", timeout.Token);

        (await fetch.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome
            .Should().Be(OptionsDataOutcome.Unavailable);
        handler.Requests.Should().ContainSingle().Which.Host.Should().Be("api.polygon.io");
    }
}
