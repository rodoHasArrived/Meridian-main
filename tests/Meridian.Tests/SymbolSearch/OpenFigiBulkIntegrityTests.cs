using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Meridian.Core.Exceptions;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.OpenFigi;
using Meridian.Infrastructure.Contracts;
using Xunit;

namespace Meridian.Tests.SymbolSearch;

public sealed class OpenFigiBulkIntegrityTests
{
    private const string Header = "X-OPENFIGI-APIKEY";

    [Fact]
    public async Task ReplansEachPostFromItsOwnCredentialAndPreservesJobOrder()
    {
        var symbols = Enumerable.Range(1, 112).Select(i => $"T{i}").ToArray();
        var selection = new Selection(new("first"), new(null), new("last"));
        var sent = new List<string>();
        using var http = new HttpClient(new Handler((request, jobs, index) =>
        {
            Assert.Equal(new[] { 100, 10, 2 }[index], jobs.Length);
            Assert.Equal(new string?[] { "first", null, "last" }[index],
                request.Headers.TryGetValues(Header, out var keys) ? keys.Single() : null);
            sent.AddRange(jobs);
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(jobs.Select(ticker => new { data = new[] { new { ticker, figi = "ZZG000000017" } } }))
            };
        }));
        using var client = new OpenFigiClient("fallback", http, credentialResolver: selection);
        var results = await client.BulkLookupByTickersAsync([" t1 ", .. symbols, "t100"]);
        Assert.Equal(symbols, sent);
        Assert.Equal(symbols.Length, results.Count);
        Assert.All(symbols, ticker => Assert.Equal("ZZG000000017", Assert.Single(results[ticker]).Figi));
    }

    [Fact]
    public async Task RemovedAuthoritativeKeyCannotFallBackOnLaterPost()
    {
        var selection = new Selection(new("first"), new(null, true));
        using var http = new HttpClient(new Handler((_, jobs, index) =>
        {
            Assert.Equal(0, index);
            return NoMatches(jobs);
        }));
        using var client = new OpenFigiClient("fallback", http, credentialResolver: selection);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.BulkLookupByTickersAsync(Enumerable.Range(1, 101).Select(i => $"T{i}")));
    }

    [Fact]
    public async Task ExplicitNoMatchKeepsItsPositionBesideValidListings()
    {
        const string body = """
            [{"warning":"No identifier found."},{"data":[{"figi":"ZZG000000026","ticker":"brk/b"}]},
             {"error":"No identifier found."}]
            """;
        using var http = new HttpClient(new Handler((_, _, _) => new(HttpStatusCode.OK) { Content = new StringContent(body) }));
        using var client = new OpenFigiClient("", http);
        var results = await client.BulkLookupByTickersAsync(["ABC", "BRK/B", "XYZ"]);
        Assert.Empty(results["ABC"]);
        Assert.Equal("ZZG000000026", Assert.Single(results["brk/b"]).Figi);
        Assert.Empty(results["XYZ"]);
    }

    [Fact]
    public async Task CancellationAfterFirstPageStopsBeforeNextDispatch()
    {
        using var stop = new CancellationTokenSource();
        var calls = 0;
        using var http = new HttpClient(new Handler((_, jobs, _) =>
        {
            calls++;
            stop.Cancel();
            return NoMatches(jobs);
        }));
        using var client = new OpenFigiClient("", http);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.BulkLookupByTickersAsync(Enumerable.Range(1, 11).Select(i => $"T{i}"), ct: stop.Token));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task RejectsOnlyWrongVenue()
    {
        const string body = """[{"data":[{"figi":"ZZG000000017","ticker":"ABC","exchCode":"UW"}]}]""";
        using var http = new HttpClient(new Handler((_, _, _) => new(HttpStatusCode.OK) { Content = new StringContent(body) }));
        using var client = new OpenFigiClient("", http);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.BulkLookupByTickersAsync(["ABC"], "UN"));
    }

    [Theory]
    [InlineData("""[{"data":[{"figi":"ZZG000000018","ticker":"ABC"}]}]""")]
    [InlineData("""[{"data":[{"figi":"ZZG000000017","ticker":"ABC","compositeFIGI":"bad"}]}]""")]
    [InlineData("null")]
    [InlineData("[")]
    [InlineData("[]")]
    [InlineData("[null]")]
    [InlineData("[{},{}]")]
    [InlineData("[{}]")]
    [InlineData("""[{"data":[]}]""")]
    [InlineData("""[{"data":[null]}]""")]
    [InlineData("""[{"error":"Exceeded results limit"}]""")]
    [InlineData("""[{"warning":"truncated"}]""")]
    [InlineData("""[{"error":"No identifier found.","warning":"No identifier found."}]""")]
    [InlineData("""[{"warning":"No identifier found.","data":[{"figi":"ZZG000000017","ticker":"ABC"}]}]""")]
    [InlineData("""[{"data":[{"ticker":"ABC"}]}]""")]
    [InlineData("""[{"data":[{"figi":"ZZG000000017"}]}]""")]
    [InlineData("""[{"data":[{"figi":"ZZG000000017","ticker":"ABC","marketSector":"Corp"}]}]""")]
    [InlineData("""[{"data":[{"figi":"ZZG000000017","ticker":"XYZ","ticker":"ABC"}]}]""")]
    [InlineData("""[{"data":[{"figi":"ZZG000000017","ticker":"ABC"},{"figi":"ZZG000000026","ticker":"XYZ"}]}]""")]
    public async Task RejectsUnprovenResult(string body)
    {
        using var http = new HttpClient(new Handler((_, _, _) => new(HttpStatusCode.OK) { Content = new StringContent(body) }));
        using var client = new OpenFigiClient("", http);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.BulkLookupByTickersAsync(["ABC"]));
    }

    [Theory]
    [InlineData(206)]
    [InlineData(500)]
    [InlineData(429)]
    [InlineData(200)]
    public async Task LateFailureNeverPublishesEarlierResults(int status)
    {
        using var http = new HttpClient(new Handler((_, jobs, index) =>
        {
            var response = NoMatches(jobs);
            if (index == 1)
            {
                response.StatusCode = (HttpStatusCode)status;
                if (status == 200)
                    response.Content.Headers.ContentRange = new(0, 1, 3);
                if (status == 429)
                    response.Headers.RetryAfter = new(TimeSpan.FromSeconds(30));
            }
            return response;
        }));
        using var client = new OpenFigiClient("", http);
        var task = client.BulkLookupByTickersAsync(Enumerable.Range(1, 11).Select(i => $"T{i}"));
        if (status == 429)
            Assert.Equal(TimeSpan.FromSeconds(30), (await Assert.ThrowsAsync<RateLimitException>(() => task)).RetryAfter);
        else
            Assert.Equal((HttpStatusCode)status, (await Assert.ThrowsAsync<HttpRequestException>(() => task)).StatusCode);
    }

    [Fact]
    public async Task InvalidInputAndSharedCredentialFailBeforeDispatch()
    {
        using var http = new HttpClient(new Handler((_, _, _) => throw new Exception("Unexpected POST")));
        using var client = new OpenFigiClient("", http);
        await Assert.ThrowsAsync<ArgumentException>(() => client.BulkLookupByTickersAsync(["ABC", " "]));
        http.DefaultRequestHeaders.Add(Header, "shared");
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.BulkLookupByTickersAsync(["ABC"]));
    }

    private static HttpResponseMessage NoMatches(string[] jobs) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(jobs.Select(_ => new { warning = "No identifier found." }))
    };

    private sealed class Selection(params Context[] contexts) : IProviderCredentialResolver
    {
        private int _index;
        public ICredentialContext CreateContext(Type providerType, IReadOnlyDictionary<string, string?>? configuredValues = null)
            => contexts[_index++];
    }

    private sealed record Context(string? Key, bool IsAuthoritative = false) : ICredentialContext
    {
        public string? Get(string name) => Key;
        public bool IsConfigured(string name) => Key is not null;
    }

    private sealed class Handler(Func<HttpRequestMessage, string[], int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private int _index;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var jobs = await request.Content!.ReadFromJsonAsync<JsonElement[]>(ct);
            return respond(request, jobs!.Select(j => j.GetProperty("idValue").GetString()!).ToArray(), _index++);
        }
    }
}
