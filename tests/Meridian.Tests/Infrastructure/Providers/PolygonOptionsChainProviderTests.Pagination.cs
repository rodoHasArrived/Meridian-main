using System.Net;
using System.Text.Json.Nodes;
using System.Web;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class PolygonOptionsChainProviderTests
{
    [Fact]
    public async Task GetExpirationsAsync_ThreePagesIncludingEmptyMiddle_ReturnsAllDistinctDates()
    {
        using var timeout = Deadline();
        var later = Expiry.AddMonths(1);
        var pages = new Queue<string>([
            Page([Reference(expiry: later)], ReferencePath + "?cursor=second"),
            Page([], ReferencePath + "?cursor=third"),
            Page([Reference(), Reference(105m, expiry: later)])
        ]);
        using var handler = new Handler((_, _) => Json(pages.Dequeue()));
        using var http = new HttpClient(handler);

        var dates = await Create(http).GetExpirationsAsync("ACME", timeout.Token);

        dates.Should().Equal(Expiry, later);
        handler.Requests.Should().HaveCount(3);
        AssertAuthenticatedPages(handler);
        HttpUtility.ParseQueryString(handler.Requests[0].Query)["limit"].Should().Be("1000");
        handler.Contents.Should().OnlyContain(content => content.IsDisposed);
    }

    [Fact]
    public async Task GetStrikesAsync_OverlappingReferencePages_ReturnsEveryDistinctStrikeInOrder()
    {
        using var timeout = Deadline();
        var pages = new Queue<string>([
            Page([Reference(110m), Reference(100m)], ReferencePath + "?cursor=second"),
            Page([Reference(100m), Reference(105m, "P")])
        ]);
        using var handler = new Handler((_, _) => Json(pages.Dequeue()));
        using var http = new HttpClient(handler);

        var strikes = await Create(http).GetStrikesAsync("ACME", Expiry, timeout.Token);

        strikes.Should().Equal(100m, 105m, 110m);
        handler.Requests.Should().HaveCount(2);
        HttpUtility.ParseQueryString(handler.Requests[0].Query)["expiration_date"].Should().Be("2026-12-18");
    }

    [Fact]
    public async Task GetChainSnapshotAsync_ReferenceAndSnapshotPages_UsesNestedIdentityAndRetainsCompletePopulation()
    {
        using var timeout = Deadline();
        var references = new Queue<string>([
            Page([Reference(110m)], ReferencePath + "?cursor=reference-two"),
            Page([Reference(100m), Reference(105m, "P")])
        ]);
        var snapshots = new Queue<string>([
            Page([Snapshot(110m)], SnapshotPath + "?cursor=second"),
            Page([], SnapshotPath + "?cursor=third"),
            Page([Snapshot(100m), Snapshot(105m, "P")])
        ]);
        using var handler = new Handler((request, _) => Json(request.RequestUri!.AbsolutePath == ReferencePath
            ? references.Dequeue() : snapshots.Dequeue()));
        using var http = new HttpClient(handler);

        var chain = await Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        chain.Should().NotBeNull();
        chain!.Strikes.Should().Equal(100m, 105m, 110m);
        chain.Calls.Select(quote => quote.Symbol).Should().BeEquivalentTo(Ticker(100m), Ticker(110m));
        chain.Puts.Should().ContainSingle().Which.Symbol.Should().Be(Ticker(105m, "P"));
        chain.Observation!.ReferencePages.Should().Be(2);
        chain.Observation.SnapshotPages.Should().Be(3);
        handler.Requests.Should().HaveCount(5);
        HttpUtility.ParseQueryString(PageRequests(handler, "chain")[0].Query)["limit"].Should().Be("250");
        AssertAuthenticatedPages(handler);
        handler.Contents.Should().OnlyContain(content => content.IsDisposed);
    }

    [Theory]
    [InlineData("expirations")]
    [InlineData("strikes")]
    [InlineData("chain")]
    public async Task PageWalk_SecondPageHttpFailure_ThrowsIncompleteInsteadOfReturningPartialData(string kind)
    {
        using var timeout = Deadline();
        var page = 0;
        using var handler = PagedHandler(kind, (_, _) => ++page == 1
            ? Json(Page([Row(kind)], PagePath(kind) + "?cursor=second"))
            : Json("{\"status\":\"ERROR\"}", HttpStatusCode.TooManyRequests));
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => FetchAsync(Create(http), kind, timeout.Token);

        var failure = (await fetch.Should().ThrowAsync<OptionsDataUnavailableException>()).Which;
        failure.Outcome.Should().Be(OptionsDataOutcome.Incomplete);
        failure.ReasonCode.Should().NotBeNullOrWhiteSpace();
        failure.PagesRead.Should().BeGreaterThan(0);
        PageRequests(handler, kind).Should().HaveCount(2);
        handler.Contents.Should().OnlyContain(content => content.IsDisposed);
    }

    [Theory]
    [InlineData("expirations", "{}")]
    [InlineData("strikes", "{\"status\":\"OK\",\"results\":null}")]
    [InlineData("chain", "{\"status\":\"ERROR\",\"results\":[]}")]
    [InlineData("chain", "{\"status\":\"OK\",\"results\":[")]
    [InlineData("strikes", "{\"results\":[]}")]
    [InlineData("strikes", "{\"status\":\"ERROR\",\"status\":\"OK\",\"results\":[]}")]
    public async Task PageWalk_MalformedContinuation_ThrowsIncomplete(string kind, string malformed)
    {
        using var timeout = Deadline();
        var page = 0;
        using var handler = PagedHandler(kind, (_, _) => Json(++page == 1
            ? Page([Row(kind)], PagePath(kind) + "?cursor=second") : malformed));
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => FetchAsync(Create(http), kind, timeout.Token);

        (await fetch.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome
            .Should().Be(OptionsDataOutcome.Incomplete);
        PageRequests(handler, kind).Should().HaveCount(2);
    }

    [Theory]
    [InlineData("expirations")]
    [InlineData("strikes")]
    [InlineData("chain")]
    public async Task PageWalk_ReorderedCursorWithStaleCredential_StopsBeforeRepeatedRequest(string kind)
    {
        using var timeout = Deadline();
        var page = 0;
        using var handler = PagedHandler(kind, (_, _) => Json(Page([Row(kind)], ++page == 1
            ? PagePath(kind) + "?cursor=second&limit=250"
            : "https://api.polygon.io" + PagePath(kind) + "?APIKEY=stale&limit=250&cursor=second")));
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => FetchAsync(Create(http), kind, timeout.Token);

        (await fetch.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome
            .Should().Be(OptionsDataOutcome.Incomplete);
        PageRequests(handler, kind).Should().HaveCount(2);
        AssertAuthenticatedPages(handler);
    }

    [Theory]
    [InlineData("expirations", "https://untrusted.example/options?cursor=next")]
    [InlineData("strikes", "http://api.polygon.io/v3/reference/options/contracts?cursor=next")]
    [InlineData("chain", "https://api.polygon.io:8443/v3/snapshot/options/ACME?cursor=next")]
    [InlineData("chain", "https://user@api.polygon.io/v3/snapshot/options/ACME?cursor=next")]
    [InlineData("chain", "https://api.polygon.io/v3/snapshot/options/ACME?cursor=next#fragment")]
    public async Task PageWalk_UntrustedContinuation_RefusesBeforeSendingCredentials(string kind, string next)
    {
        using var timeout = Deadline();
        using var handler = PagedHandler(kind, (_, _) => Json(Page([Row(kind)], next)));
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => FetchAsync(Create(http), kind, timeout.Token);

        (await fetch.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome
            .Should().Be(OptionsDataOutcome.Incomplete);
        PageRequests(handler, kind).Should().ContainSingle();
        handler.Requests.Should().OnlyContain(uri => uri.Host == "api.polygon.io" && uri.Scheme == "https");
    }

    [Theory]
    [InlineData("expirations")]
    [InlineData("strikes")]
    [InlineData("chain")]
    public async Task PageWalk_UnendingUniqueCursors_StopsAtBoundAndWithholdsPopulation(string kind)
    {
        using var timeout = Deadline();
        var page = 0;
        using var handler = PagedHandler(kind, (_, _) => Json(Page([Row(kind)], PagePath(kind) + $"?cursor={++page}")));
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => FetchAsync(Create(http), kind, timeout.Token);

        (await fetch.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome
            .Should().Be(OptionsDataOutcome.Incomplete);
        PageRequests(handler, kind).Should().HaveCount(20);
    }

    [Theory]
    [InlineData("expirations")]
    [InlineData("strikes")]
    [InlineData("chain")]
    public async Task PageWalk_ValidEmptyListing_RemainsAnEmptyOutcome(string kind)
    {
        using var timeout = Deadline();
        using var handler = new Handler((_, _) => Json(Page([])));
        using var http = new HttpClient(handler);

        var result = await FetchAsync(Create(http), kind, timeout.Token);

        if (kind == "chain")
            result.Should().BeNull();
        else if (kind == "strikes")
            ((IReadOnlyList<decimal>)result!).Should().BeEmpty();
        else
            ((IReadOnlyList<DateOnly>)result!).Should().BeEmpty();
    }

    [Theory]
    [InlineData("expirations")]
    [InlineData("strikes")]
    [InlineData("chain")]
    public async Task PageWalk_PartialHttpResponse_CannotEstablishCompleteCoverage(string kind)
    {
        using var timeout = Deadline();
        using var handler = PagedHandler(kind, (_, _) => Json(Page([Row(kind)]), HttpStatusCode.PartialContent));
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => FetchAsync(Create(http), kind, timeout.Token);

        await fetch.Should().ThrowAsync<OptionsDataUnavailableException>();
    }

    private static JsonObject Row(string kind) => kind == "chain" ? Snapshot() : Reference();
    private static string PagePath(string kind) => kind == "chain" ? SnapshotPath : ReferencePath;

    private static Handler PagedHandler(string kind, Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> respond)
        => new((request, ct) => kind == "chain" && request.RequestUri!.AbsolutePath == ReferencePath
            ? Json(Page([Reference()])) : respond(request, ct));

    private static void AssertAuthenticatedPages(Handler handler)
        => handler.Requests.Should().AllSatisfy(uri =>
        {
            var query = HttpUtility.ParseQueryString(uri.Query);
            query.GetValues("apiKey").Should().Equal(ApiKey);
            uri.Query.Should().NotContain("stale");
        });
}
