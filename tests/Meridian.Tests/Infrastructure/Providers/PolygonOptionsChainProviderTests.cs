using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using FluentAssertions;
using Meridian.Core.Exceptions;
using Meridian.Infrastructure.Adapters.Polygon;
using NSubstitute;

namespace Meridian.Tests.Infrastructure.Providers;

/// <summary>
/// Synthetic options-chain admission scenarios: large listings, interrupted pagination,
/// adjusted deliverables and independently timed market observations. Wire fields follow
/// Massive's options reference and snapshot APIs; these fixtures are not live certification.
/// </summary>
[Trait("Category", "Unit")]
public sealed partial class PolygonOptionsChainProviderTests : IDisposable
{
    private const string ApiKey = "synthetic-polygon-key+with&reserved";
    private const string ReferencePath = "/v3/reference/options/contracts";
    private const string SnapshotPath = "/v3/snapshot/options/ACME";
    private static readonly DateOnly Expiration = new(2026, 12, 18);
    private static readonly DateTimeOffset RetrievedAt = new(2026, 12, 9, 17, 30, 0, TimeSpan.Zero);
    private static readonly long QuoteNanos = new DateTimeOffset(2026, 12, 9, 17, 0, 0, TimeSpan.Zero)
        .ToUnixTimeSeconds() * 1_000_000_000 + 123_456_789;
    private static readonly long TradeNanos = QuoteNanos - 5_000_000_000;
    private static readonly long UnderlyingNanos = QuoteNanos - 900_000_000_000;
    private static readonly long DayNanos = QuoteNanos - 60_000_000_000;
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(15));
    private CancellationToken TestToken => _timeout.Token;

    [Fact]
    public async Task GetChainSnapshotAsync_LargeListedExpiration_ReturnsAll650ContractsFromThreePages()
    {
        using var handler = new RecordingHandler((request, _) =>
        {
            var uri = request.RequestUri!;
            var query = HttpUtility.ParseQueryString(uri.Query);
            query["apiKey"].Should().Be(ApiKey);
            var page = int.TryParse(query["cursor"], out var cursor) ? cursor : 0;
            var isReference = uri.AbsolutePath == ReferencePath;
            var rows = Enumerable.Range(page * 250, Math.Min(250, 650 - page * 250))
                .Select(index => isReference ? Reference(100m + index) : Snapshot(100m + index));
            return Page(rows, page < 2 ? Continuation(uri.AbsolutePath, (page + 1).ToString(CultureInfo.InvariantCulture)) : null);
        });
        using var http = new HttpClient(handler);
        var provider = CreateSut(http);

        var chain = await provider.GetChainSnapshotAsync("ACME", Expiration, ct: TestToken);

        chain.Should().NotBeNull();
        chain!.TotalContracts.Should().Be(650);
        chain.Calls.Select(quote => quote.Symbol).Should().OnlyHaveUniqueItems();
        chain.Strikes.Should().Equal(Enumerable.Range(100, 650).Select(strike => (decimal)strike));
        handler.Requests.Count(uri => uri.AbsolutePath == ReferencePath).Should().Be(3);
        handler.Requests.Count(uri => uri.AbsolutePath == SnapshotPath).Should().Be(3);
        HttpUtility.ParseQueryString(handler.Requests[0].Query)["expiration_date"].Should().Be("2026-12-18");
    }

    [Fact]
    public async Task GetExpirationsAsync_ContractPagesSpanDifferentDates_ReturnsEveryDistinctExpiration()
    {
        using var handler = new RecordingHandler((request, _) =>
        {
            var cursor = HttpUtility.ParseQueryString(request.RequestUri!.Query)["cursor"];
            return cursor switch
            {
                null => Page([Reference(100m, expiration: new DateOnly(2027, 1, 15))], Continuation(ReferencePath, "second")),
                "second" => Page([Reference(105m), Reference(110m)], Continuation(ReferencePath, "third")),
                _ => Page([Reference(95m, expiration: new DateOnly(2026, 12, 11))]),
            };
        });
        using var http = new HttpClient(handler);

        var dates = await CreateSut(http).GetExpirationsAsync("ACME", TestToken);

        dates.Should().Equal(new DateOnly(2026, 12, 11), Expiration, new DateOnly(2027, 1, 15));
        handler.Requests.Should().HaveCount(3);
        HttpUtility.ParseQueryString(handler.Requests[0].Query)["underlying_ticker"].Should().Be("ACME");
    }

    [Fact]
    public async Task GetStrikesAsync_CallAndPutListingsAcrossPages_PreservesFractionalStrikesAndDeduplicates()
    {
        using var handler = new RecordingHandler((request, _) =>
            HttpUtility.ParseQueryString(request.RequestUri!.Query)["cursor"] is null
                ? Page([Reference(100.125m), Reference(100m)], Continuation(ReferencePath, "second"))
                : Page([Reference(100.125m, right: "put"), Reference(100.126m)]));
        using var http = new HttpClient(handler);

        var strikes = await CreateSut(http).GetStrikesAsync("ACME", Expiration, TestToken);

        strikes.Should().Equal(100m, 100.125m, 100.126m);
        handler.Requests.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("expirations")]
    [InlineData("strikes")]
    [InlineData("chain")]
    public async Task Retrieval_FinalPageThrottled_DoesNotPublishEarlierPages(string operation)
    {
        var page = 0;
        using var handler = new RecordingHandler((request, _) =>
        {
            if (operation == "chain" && request.RequestUri!.AbsolutePath == ReferencePath)
                return Page(Enumerable.Range(100, 3).Select(strike => Reference(strike)));
            page++;
            if (page == 3)
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            var path = operation == "chain" ? SnapshotPath : ReferencePath;
            return Page([operation == "chain" ? Snapshot(99m + page) : Reference(99m + page)],
                Continuation(path, page.ToString(CultureInfo.InvariantCulture)));
        });
        using var http = new HttpClient(handler);

        var failure = await ReadAsync(CreateSut(http), operation, TestToken)
            .Should().ThrowAsync<ProviderSearchException>();

        failure.Which.Failure.Should().Be(ProviderSearchFailure.Throttled);
        page.Should().Be(3);
    }

    [Theory]
    [InlineData("expirations")]
    [InlineData("strikes")]
    [InlineData("chain")]
    public async Task Retrieval_RepeatedCredentialReorderedCursor_StopsBeforeRequestingItAgain(string operation)
    {
        var page = 0;
        var path = operation == "chain" ? SnapshotPath : ReferencePath;
        using var handler = new RecordingHandler((request, _) =>
        {
            if (operation == "chain" && request.RequestUri!.AbsolutePath == ReferencePath)
                return Page([Reference(100m), Reference(101m)]);
            page++;
            var continuation = page == 1
                ? $"https://api.polygon.io{path}?cursor=repeat&limit=250"
                : $"https://api.polygon.io{path}?apiKey=obsolete&limit=250&cursor=repeat";
            return Page([operation == "chain" ? Snapshot(99m + page) : Reference(99m + page)], continuation);
        });
        using var http = new HttpClient(handler);

        var failure = await ReadAsync(CreateSut(http), operation, TestToken)
            .Should().ThrowAsync<ProviderSearchException>();

        failure.Which.Failure.Should().Be(ProviderSearchFailure.IncompleteResponse);
        page.Should().Be(2);
    }

    [Theory]
    [InlineData("https://untrusted.example/v3/reference/options/contracts?cursor=two")]
    [InlineData("http://api.polygon.io/v3/reference/options/contracts?cursor=two")]
    [InlineData("https://api.polygon.io:444/v3/reference/options/contracts?cursor=two")]
    [InlineData("https://user@api.polygon.io/v3/reference/options/contracts?cursor=two")]
    [InlineData("https://api.polygon.io/v3/reference/options/contracts?cursor=two#fragment")]
    [InlineData("https://api.polygon.io/v3/reference/tickers?cursor=two")]
    public async Task GetExpirationsAsync_UntrustedContinuation_NeverSendsCredentialsToIt(string continuation)
    {
        using var handler = new RecordingHandler((_, _) => Page([Reference()], continuation));
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => CreateSut(http).GetExpirationsAsync("ACME", TestToken);
        var failure = await fetch.Should().ThrowAsync<ProviderSearchException>();

        failure.Which.Failure.Should().Be(ProviderSearchFailure.MalformedPayload);
        failure.Which.ToString().Should().NotContain(ApiKey).And.NotContain("obsolete");
        handler.Requests.Should().ContainSingle().Which.Host.Should().Be("api.polygon.io");
    }

    [Theory]
    [InlineData("expirations", 100)]
    [InlineData("chain", 40)]
    public async Task Retrieval_UnendingDistinctCursors_StopsAtTheDocumentedPageCeiling(string operation, int maximumPages)
    {
        var page = 0;
        var path = operation == "chain" ? SnapshotPath : ReferencePath;
        using var handler = new RecordingHandler((request, _) =>
        {
            if (operation == "chain" && request.RequestUri!.AbsolutePath == ReferencePath)
                return Page(Enumerable.Range(100, maximumPages).Select(strike => Reference(strike)));
            page++;
            return Page([operation == "chain" ? Snapshot(99m + page) : Reference(99m + page)],
                Continuation(path, page.ToString(CultureInfo.InvariantCulture)));
        });
        using var http = new HttpClient(handler);

        var failure = await ReadAsync(CreateSut(http), operation, TestToken)
            .Should().ThrowAsync<ProviderSearchException>();

        failure.Which.Failure.Should().Be(ProviderSearchFailure.IncompleteResponse);
        page.Should().Be(maximumPages);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"status\":\"OK\",\"results\":null}")]
    [InlineData("{\"status\":\"ERROR\",\"results\":[]}")]
    [InlineData("{\"status\":\"OK\",\"results\":[null]}")]
    [InlineData("{not-json")]
    public async Task GetExpirationsAsync_MalformedListing_IsNotAnEmptySuccessfulDiscovery(string payload)
    {
        using var handler = new RecordingHandler((_, _) => Json(payload));
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => CreateSut(http).GetExpirationsAsync("ACME", TestToken);
        var failure = await fetch.Should().ThrowAsync<ProviderSearchException>();

        failure.Which.Failure.Should().Be(ProviderSearchFailure.MalformedPayload);
    }

    [Fact]
    public async Task GetExpirationsAsync_ExplicitEmptyFinalPage_IsACompleteEmptyListing()
    {
        using var handler = new RecordingHandler((_, _) => Page([]));
        using var http = new HttpClient(handler);

        (await CreateSut(http).GetExpirationsAsync("ACME", TestToken)).Should().BeEmpty();
        handler.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData("expirations")]
    [InlineData("chain")]
    public async Task Retrieval_CallerCancelsContinuation_PropagatesCancellation(string operation)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var page = 0;
        using var handler = new RecordingHandler((request, ct) =>
        {
            if (operation == "chain" && request.RequestUri!.AbsolutePath == ReferencePath)
                return Page([Reference(100m), Reference(101m)]);
            if (++page == 2)
            {
                cancellation.Cancel();
                ct.ThrowIfCancellationRequested();
            }
            return Page([operation == "chain" ? Snapshot() : Reference()],
                Continuation(operation == "chain" ? SnapshotPath : ReferencePath, "second"));
        });
        using var http = new HttpClient(handler);

        await ReadAsync(CreateSut(http), operation, cancellation.Token)
            .Should().ThrowAsync<OperationCanceledException>();
        page.Should().Be(2);
    }

    [Fact]
    public async Task GetChainSnapshotAsync_TransportTimeout_IsUnavailableRatherThanCallerCancellation()
    {
        using var handler = new RecordingHandler((_, _) => throw new TaskCanceledException("Synthetic HTTP timeout."));
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, ct: TestToken);
        var failure = await fetch.Should().ThrowAsync<ProviderSearchException>();

        failure.Which.Failure.Should().Be(ProviderSearchFailure.TransportError);
        TestToken.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task GetExpirationsAsync_TransportErrorContainsRequestUri_DoesNotExposeTheCredential()
    {
        using var handler = new RecordingHandler((_, _) =>
            throw new HttpRequestException($"Synthetic request failed: https://api.polygon.io{ReferencePath}?apiKey={ApiKey}"));
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => CreateSut(http).GetExpirationsAsync("ACME", TestToken);
        var failure = await fetch.Should().ThrowAsync<ProviderSearchException>();

        failure.Which.Failure.Should().Be(ProviderSearchFailure.TransportError);
        failure.Which.ToString().Should().NotContain(ApiKey);
    }

    [Fact]
    public async Task GetChainSnapshotAsync_CancelledBeforeAcquisition_DoesNotIssueRequests()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        cancellation.Cancel();
        using var handler = ChainHandler(Reference(), Snapshot());
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, ct: cancellation.Token);

        await fetch.Should().ThrowAsync<OperationCanceledException>();
        handler.Requests.Should().BeEmpty();
    }

    private static Func<Task> ReadAsync(PolygonOptionsChainProvider provider, string operation, CancellationToken ct)
        => operation switch
        {
            "expirations" => () => provider.GetExpirationsAsync("ACME", ct),
            "strikes" => () => provider.GetStrikesAsync("ACME", Expiration, ct),
            _ => () => provider.GetChainSnapshotAsync("ACME", Expiration, ct: ct),
        };

    private static PolygonOptionsChainProvider CreateSut(HttpClient http)
        => new(Substitute.For<IHttpClientFactory>(), apiKey: ApiKey, httpClient: http, timeProvider: new FixedClock());

    private static string Continuation(string path, string cursor)
        => $"https://api.polygon.io{path}?cursor={cursor}";

    private static string NativeTicker(decimal strike = 100m, string right = "call", DateOnly? expiration = null)
        => "O:ACME" + (expiration ?? Expiration).ToString("yyMMdd", CultureInfo.InvariantCulture)
            + (right == "put" ? "P" : "C") + (strike * 1000m).ToString("00000000", CultureInfo.InvariantCulture);

    private static JsonObject Reference(decimal strike = 100m, string right = "call", DateOnly? expiration = null)
        => new()
        {
            ["ticker"] = NativeTicker(strike, right, expiration),
            ["underlying_ticker"] = "ACME",
            ["expiration_date"] = (expiration ?? Expiration).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["strike_price"] = strike,
            ["contract_type"] = right,
            ["exercise_style"] = "american",
            ["shares_per_contract"] = 100,
            ["type"] = "standard",
            ["underlying_type"] = "equity",
            ["primary_exchange"] = "XNAS",
        };

    private static JsonObject Snapshot(decimal strike = 100m, string right = "call")
        => new()
        {
            ["details"] = new JsonObject
            {
                ["ticker"] = NativeTicker(strike, right),
                ["expiration_date"] = "2026-12-18",
                ["strike_price"] = strike,
                ["contract_type"] = right,
                ["exercise_style"] = "american",
                ["shares_per_contract"] = 100,
            },
            ["last_quote"] = new JsonObject
            {
                ["bid"] = 5.25m,
                ["ask"] = 5.75m,
                ["bid_size"] = 8,
                ["ask_size"] = 4,
                ["last_updated"] = QuoteNanos,
                ["timeframe"] = "REAL-TIME",
            },
            ["last_trade"] = new JsonObject { ["price"] = 5.5m, ["sip_timestamp"] = TradeNanos, ["timeframe"] = "REAL-TIME" },
            ["underlying_asset"] = new JsonObject
            {
                ["ticker"] = "ACME",
                ["price"] = 105m,
                ["last_updated"] = UnderlyingNanos,
                ["timeframe"] = "DELAYED",
            },
            ["day"] = new JsonObject { ["close"] = 5.4m, ["previous_close"] = 5.1m, ["volume"] = 87, ["last_updated"] = DayNanos },
            ["open_interest"] = 150,
        };

    private static HttpResponseMessage Page(IEnumerable<JsonObject> rows, string? next = null)
        => Json(new JsonObject
        {
            ["status"] = "OK",
            ["request_id"] = "synthetic-page",
            ["results"] = new JsonArray(rows.Select(row => row.DeepClone()).ToArray()),
            ["next_url"] = next,
        }.ToJsonString());

    private static HttpResponseMessage Json(string payload)
        => new(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };

    private sealed class RecordingHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request.RequestUri!);
            return Task.FromResult(responder(request, cancellationToken));
        }
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => RetrievedAt;
    }

    public void Dispose() => _timeout.Dispose();
}
