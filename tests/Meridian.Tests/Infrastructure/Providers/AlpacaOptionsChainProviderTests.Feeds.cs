using System.Net;
using System.Web;
using FluentAssertions;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using NSubstitute;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class AlpacaOptionsChainProviderTests
{
    [Theory]
    [InlineData("indicative", true)]
    [InlineData("opra", false)]
    [InlineData(null, true)]
    public async Task GetChainSnapshotAsync_GovernedOptionsFeed_IsExplicitAndRetained(string? feed, bool indicative)
    {
        using var timeout = Deadline();
        using var handler = Market();
        using var http = new HttpClient(handler);

        var chain = await Create(http, feed: feed).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        var actualFeed = feed ?? "indicative";
        var request = handler.Requests.Single(uri => uri.AbsolutePath == SnapshotPath);
        HttpUtility.ParseQueryString(request.Query)["feed"].Should().Be(actualFeed);
        var observation = chain!.Calls.Single().Observation!;
        observation.Quote.Feed.Should().Be(actualFeed);
        observation.Trade!.Feed.Should().Be(actualFeed);
        observation.Quote.IsIndicative.Should().Be(indicative);
        observation.IsIndicative.Should().Be(indicative);
        observation.Trade.IsDelayed.Should().Be(indicative,
            "the indicative trade feed is delayed, while its quotes are indicative derivatives");
        observation.Quote.SourceTimestamp.Should().Be(SourceTime(QuoteNanoseconds));
    }

    [Theory]
    [InlineData("iex", false)]
    [InlineData("sip", false)]
    [InlineData("delayed_sip", true)]
    public async Task GetChainSnapshotAsync_IndependentUnderlyingFeed_RetainsItsOwnDelay(string feed, bool delayed)
    {
        using var timeout = Deadline();
        using var handler = Market();
        using var http = new HttpClient(handler);

        var chain = await Create(http, feed: "opra", underlyingFeed: feed)
            .GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        var request = handler.Requests.Single(uri => uri.AbsolutePath == UnderlyingPath);
        HttpUtility.ParseQueryString(request.Query)["feed"].Should().Be(feed);
        var observation = chain!.Calls.Single().Observation!;
        observation.Underlying.Feed.Should().Be(feed);
        observation.Underlying.IsDelayed.Should().Be(delayed);
        observation.Quote.Feed.Should().Be("opra");
        observation.Quote.IsDelayed.Should().BeFalse();
        observation.IsDelayed.Should().Be(delayed);
    }

    [Theory]
    [InlineData(false, "N")]
    [InlineData(true, "N")]
    [InlineData(false, "")]
    [InlineData(true, null)]
    public async Task IexUnderlying_ContradictoryVenueCannotSetOptionPriceOrStrikeRange(bool single, string? exchange)
    {
        using var timeout = Deadline();
        var underlying = Underlying();
        if (single)
            underlying["feed"] = "iex";
        underlying["trade"]!["x"] = exchange;
        underlying["trade"]!["t"] = "2022-03-02T16:08:09.123456Z";
        using var handler = Market(underlying: underlying);
        using var http = new HttpClient(handler);
        var provider = Create(http, underlyingFeed: "iex");

        Func<Task> read = single
            ? () => provider.GetOptionQuoteAsync(RequestedContract(), timeout.Token)
            : () => provider.GetChainSnapshotAsync("ACME", Expiry, strikeRange: 0, ct: timeout.Token);

        var error = (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which;
        error.Outcome.Should().Be(OptionsDataOutcome.Unavailable);
        error.ReasonCode.Should().Be("underlying-exchange-mismatch");
        var request = handler.Requests.Single(uri => uri.AbsolutePath == UnderlyingPath);
        HttpUtility.ParseQueryString(request.Query)["feed"].Should().Be("iex");
    }

    [Theory]
    [InlineData("sip", "N")]
    [InlineData("delayed_sip", "N")]
    [InlineData("iex", "V")]
    public async Task UnderlyingVenueAgreesWithRequestedFeed_RetainsTheOriginalSaleTime(string feed, string exchange)
    {
        using var timeout = Deadline();
        var underlying = Underlying();
        underlying["trade"]!["x"] = exchange;
        underlying["trade"]!["t"] = "2022-03-02T16:08:09.123456Z";
        using var handler = Market(underlying: underlying);
        using var http = new HttpClient(handler);

        var chain = await Create(http, underlyingFeed: feed)
            .GetChainSnapshotAsync("ACME", Expiry, strikeRange: 0, ct: timeout.Token);

        var evidence = chain!.Observation!.Underlying!;
        evidence.Feed.Should().Be(feed);
        evidence.SourceTimestampText.Should().Be("2022-03-02T16:08:09.123456Z");
        evidence.ReceiptTimestamp.Should().Be(ReceiptTime);
    }

    [Fact]
    public async Task GetChainSnapshotAsync_OpraEntitlementDenied_DoesNotRetryIndicative()
    {
        using var timeout = Deadline();
        using var handler = new Handler((request, _) => request.RequestUri!.AbsolutePath == SnapshotPath
            ? Json("{\"message\":\"subscription does not permit OPRA\"}", HttpStatusCode.Forbidden)
            : DefaultResponse(request));
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http, feed: "opra").GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        await read.Should().ThrowAsync<OptionsDataUnavailableException>();
        var requests = handler.Requests.Where(uri => uri.AbsolutePath == SnapshotPath).ToArray();
        requests.Should().ContainSingle();
        HttpUtility.ParseQueryString(requests[0].Query)["feed"].Should().Be("opra");
        handler.Requests.Should().NotContain(uri => uri.Query.Contains("indicative", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("delayed_opra", "iex")]
    [InlineData("unknown", "iex")]
    [InlineData("", "iex")]
    [InlineData("opra", "unknown")]
    public async Task OptionsRead_UnsupportedConfiguredFeed_IsUnavailableWithoutSubstitution(string feed, string underlyingFeed)
    {
        using var timeout = Deadline();
        using var handler = Market();
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http, feed: feed, underlyingFeed: underlyingFeed)
            .GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome
            .Should().Be(OptionsDataOutcome.Unavailable);
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task GetChainSnapshotAsync_ResponseReportsDifferentFeed_RejectsSubstitutedObservation()
    {
        using var timeout = Deadline();
        var page = System.Text.Json.Nodes.JsonNode.Parse(Snapshots([(Ticker(), Snapshot())]))!;
        page["feed"] = "indicative";
        using var handler = new Handler((request, _) => request.RequestUri!.AbsolutePath == SnapshotPath
            ? Json(page.ToJsonString()) : DefaultResponse(request));
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http, feed: "opra").GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        await read.Should().ThrowAsync<OptionsDataUnavailableException>();
        handler.Requests.Count(uri => uri.AbsolutePath == SnapshotPath).Should().Be(1);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task GetExpirationsAsync_FirstRequestRefused_IsUnavailableNotSuccessfullyEmpty(HttpStatusCode status)
    {
        using var timeout = Deadline();
        using var handler = new Handler((_, _) => Json("{\"message\":\"refused\"}", status));
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http).GetExpirationsAsync("ACME", timeout.Token);

        (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome
            .Should().Be(OptionsDataOutcome.Unavailable);
        handler.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData("expirations")]
    [InlineData("strikes")]
    [InlineData("chain")]
    [InlineData("quote")]
    public async Task OptionsRead_MissingCredentials_IsUnavailableWithoutSendingRequest(string operation)
    {
        using var timeout = Deadline();
        using var handler = Market();
        using var http = new HttpClient(handler);
        var provider = new AlpacaOptionsChainProvider(Substitute.For<IHttpClientFactory>(),
            keyId: "", secretKey: "", httpClient: http, useSandbox: true, timeProvider: new FixedClock());

        Func<Task> read = () => FetchAsync(provider, operation, timeout.Token);

        (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome
            .Should().Be(OptionsDataOutcome.Unavailable);
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("key")]
    [InlineData("secret")]
    public async Task OptionsRead_CredentialContainsHeaderControlCharacters_FailsSafelyWithoutSendingRequest(string invalidCredential)
    {
        using var timeout = Deadline();
        const string injected = "injected-secret\r\nX-Untrusted: forbidden";
        using var handler = Market();
        using var http = new HttpClient(handler);

        Func<Task> read = () => new AlpacaOptionsChainProvider(Substitute.For<IHttpClientFactory>(),
            keyId: invalidCredential == "key" ? injected : KeyId,
            secretKey: invalidCredential == "secret" ? injected : SecretKey,
            httpClient: http, useSandbox: true, timeProvider: new FixedClock())
            .GetExpirationsAsync("ACME", timeout.Token);

        var error = (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which;
        error.Outcome.Should().Be(OptionsDataOutcome.Unavailable);
        error.ToString().Should().NotContain("injected-secret").And.NotContain("X-Untrusted");
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("transport")]
    public async Task GetExpirationsAsync_ProviderFailure_RetainsSafeUnavailableDiagnostic(string failure)
    {
        using var timeout = Deadline();
        using var handler = new Handler((Func<HttpRequestMessage, CancellationToken, HttpResponseMessage>)((_, _) =>
        {
            if (failure == "timeout")
                throw new TaskCanceledException("Timed out: " + SecretKey);
            throw new HttpRequestException("Transport failed: https://data.alpaca.markets?key=" + KeyId + "&secret=" + SecretKey);
        }));
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http).GetExpirationsAsync("ACME", timeout.Token);

        var error = (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which;
        error.Outcome.Should().Be(OptionsDataOutcome.Unavailable);
        error.ToString().Should().NotContain(KeyId).And.NotContain(SecretKey);
        timeout.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task GetExpirationsAsync_Redirect_IsUnavailableWithoutSendingCredentialsToLocation()
    {
        using var timeout = Deadline();
        using var handler = new Handler((_, _) =>
        {
            var response = Json("{}", HttpStatusCode.Redirect);
            response.Headers.Location = new Uri("https://untrusted.example/options");
            return response;
        });
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http).GetExpirationsAsync("ACME", timeout.Token);

        await read.Should().ThrowAsync<OptionsDataUnavailableException>();
        handler.Requests.Should().ContainSingle().Which.Host.Should().Be("paper-api.alpaca.markets");
    }
}
