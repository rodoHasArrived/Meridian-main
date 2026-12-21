using FluentAssertions;
using System.Net;
using Meridian.Application.Commands;
using Meridian.Contracts.SecurityMaster;
using Meridian.Platform.Results;
using NSubstitute;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Polygon;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.Infrastructure.Providers;

[Collection("Sequential")]
public sealed class PolygonSecurityMasterIngestProviderTests
{
    [Fact]
    public async Task PolygonCommand_MissingKey_ReturnsConfigurationErrorWithoutWrites()
    {
        using var environment = new EnvironmentVariableScope().Set("POLYGON_API_KEY", null).Set("POLYGON__APIKEY", null);
        var service = Substitute.For<ISecurityMasterService>();
        var command = new SecurityMasterCommands(null, Serilog.Core.Logger.None, service);

        var result = await command.ExecuteAsync(["--security-master-ingest", "--provider", "polygon"]);

        result.Error.Should().Be(ErrorCode.ConfigurationInvalid);
        service.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("CS", "Equity")]
    [InlineData("OS", "Equity")]
    [InlineData("ETF", "ETF")]
    [InlineData("ETV", "ETF")]
    [InlineData("PFD", "PreferredEquity")]
    [InlineData("ADRC", "ADR")]
    [InlineData("WARRANT", "Warrant")]
    [InlineData("RIGHT", "Right")]
    [InlineData("INDEX", "Index")]
    [InlineData("FUND", "Fund")]
    public async Task FetchAllAsync_PreservesSupportedTypesAndExcludesNotes(string type, string expected)
    {
        using var environment = new EnvironmentVariableScope().Set("POLYGON_API_KEY", "synthetic-key");
        using var handler = new StubHandler((_, _) => Json($$"""
            {"status":"OK","results":[
              {"ticker":"GOOD","type":"{{type}}","currency_name":"usd"},
              {"ticker":"NOTE","type":"ETN","currency_name":"usd"}
            ]}
            """));
        using var client = new HttpClient(handler);
        using var provider = new PolygonSecurityMasterIngestProvider(NullLogger<PolygonSecurityMasterIngestProvider>.Instance, client);

        var request = (await provider.FetchAllAsync()).Single();
        request.AssetClass.Should().Be(expected);
        request.SourceRecordId.Should().Be("GOOD");
        request.AssetSpecificTerms.GetProperty("polygonType").GetString().Should().Be(type);
    }

    [Fact]
    public async Task FetchMappingsAsync_MixedPages_OnlyKnownCompleteRecordsCanBeAdmitted()
    {
        using var environment = new EnvironmentVariableScope().Set("POLYGON_API_KEY", "synthetic-key");
        using var handler = new StubHandler((_, index) => Json(index == 1 ? """
            {"status":"OK","results":[
              {"ticker":"NOTE","type":"ETN","primary_exchange":"XNAS","composite_figi":"FIGI1","currency_name":"eur"},
              {"ticker":"OTHER","type":" Mystery ","currency_name":"usd"},
              {"ticker":"ABSENT","type":"CS"},
              {"ticker":"NULL","type":"ETF","currency_name":null}
            ],"next_url":"https://api.polygon.io/v3/reference/tickers?cursor=next"}
            """ : """
            {"status":"OK","results":[
              {"ticker":"BLANK","type":"CS","currency_name":" "},
              {"ticker":"UNTYPED","currency_name":"usd"},
              {"type":"CS","currency_name":"usd"},
              {"ticker":"VALID","type":"ETF","currency_name":"cad","primary_exchange":"XTSE","composite_figi":"FIGI2","share_class_figi":"CLASS2"}
            ]}
            """));
        using var client = new HttpClient(handler);
        using var limiter = new RateLimiter(1000, TimeSpan.FromHours(1));
        using var provider = new PolygonSecurityMasterIngestProvider(NullLogger<PolygonSecurityMasterIngestProvider>.Instance, client, limiter);

        var rows = await provider.FetchMappingsAsync();

        rows.Select(row => row.Status.ToString()).Should().Equal("Unsupported", "Unsupported",
            "Incomplete", "Incomplete", "Incomplete", "Incomplete", "Incomplete", "Supported");
        rows[0].Source.Should().Be(new PolygonReferenceSource("NOTE", "ETN", true, "eur", "XNAS", "FIGI1"));
        rows[1].Source.Type.Should().Be(" Mystery ");
        rows[2].Source.CurrencyPresent.Should().BeFalse();
        rows[3].Source.CurrencyPresent.Should().BeTrue();
        rows[4].Source.Currency.Should().Be(" ");
        rows.Take(7).Should().OnlyContain(row => row.Request == null && !string.IsNullOrEmpty(row.ReviewAction));
        var request = rows.Single(row => row.Request != null).Request!;
        rows.Last().Source.ShareClassFigi.Should().Be("CLASS2");
        request.AssetClass.Should().Be("ETF");
        request.CommonTerms.GetProperty("currency").GetString().Should().Be("cad");
        request.CommonTerms.GetProperty("exchangeCode").GetString().Should().Be("XTSE");
        request.Identifiers.Select(id => id.Value).Should().Equal("VALID", "FIGI2");
        request.AssetSpecificTerms.GetProperty("polygonType").GetString().Should().Be("ETF");
    }

    [Fact]
    public async Task FetchAllAsync_MissingConfigurationDoesNotLookLikeEmptySuccess()
    {
        using var environment = new EnvironmentVariableScope().Set("POLYGON_API_KEY", " ").Set("POLYGON__APIKEY", null);
        using var handler = new StubHandler((_, _) => Json("""{"status":"OK","results":[]}"""));
        using var client = new HttpClient(handler);
        using var missing = new PolygonSecurityMasterIngestProvider(NullLogger<PolygonSecurityMasterIngestProvider>.Instance, client);
        await Assert.ThrowsAsync<PolygonConfigurationException>(() => missing.FetchAllAsync());
        handler.Requests.Should().Be(0);

        environment.Set("POLYGON__APIKEY", "synthetic-key");
        using var configured = new PolygonSecurityMasterIngestProvider(NullLogger<PolygonSecurityMasterIngestProvider>.Instance, client);
        (await configured.FetchMappingsAsync()).Should().BeEmpty();
        handler.Requests.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FetchAllAsync_FailedPageNeverReturnsAnApparentlyCompletePartialResult(bool afterFirstPage)
    {
        using var environment = new EnvironmentVariableScope().Set("POLYGON_API_KEY", "synthetic-key");
        using var handler = new StubHandler((_, index) => afterFirstPage && index == 1
            ? Json("""{"status":"OK","results":[{"ticker":"SPY"}],"next_url":"https://api.polygon.io/v3/reference/tickers?cursor=next"}""")
            : new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("synthetic-secret-body") });
        using var client = new HttpClient(handler);
        using var limiter = new RateLimiter(1000, TimeSpan.FromHours(1));
        using var provider = new PolygonSecurityMasterIngestProvider(NullLogger<PolygonSecurityMasterIngestProvider>.Instance, client, limiter);

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => provider.FetchAllAsync());

        failure.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        failure.Message.Should().NotContain("synthetic-secret-body").And.NotContain("synthetic-key");
        handler.Requests.Should().Be(afterFirstPage ? 2 : 1);
        handler.Contents.Should().OnlyContain(content => content.IsDisposed);
    }

    [Fact]
    public async Task FetchAllAsync_RepeatedCursorStopsBeforeRequestingItAgain()
    {
        using var environment = new EnvironmentVariableScope().Set("POLYGON_API_KEY", "synthetic-key");
        using var handler = new StubHandler((_, _) => Json("""{"status":"OK","results":[],"next_url":"https://api.polygon.io/v3/reference/tickers?cursor=repeat"}"""));
        using var client = new HttpClient(handler);
        using var limiter = new RateLimiter(1000, TimeSpan.FromHours(1));
        using var provider = new PolygonSecurityMasterIngestProvider(NullLogger<PolygonSecurityMasterIngestProvider>.Instance, client, limiter);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.FetchAllAsync(ct: deadline.Token));

        handler.Requests.Should().Be(2);
        handler.Contents.Should().OnlyContain(content => content.IsDisposed);
    }

    [Theory]
    [InlineData("https://untrusted.example/tickers")]
    [InlineData("http://api.polygon.io/v3/reference/tickers")]
    public async Task FetchAllAsync_UntrustedContinuationNeverReceivesARequest(string nextUrl)
    {
        using var environment = new EnvironmentVariableScope().Set("POLYGON_API_KEY", "synthetic-key");
        using var handler = new StubHandler((_, _) => Json(System.Text.Json.JsonSerializer.Serialize(new { status = "OK", results = Array.Empty<object>(), next_url = nextUrl })));
        using var client = new HttpClient(handler);
        using var limiter = new RateLimiter(1000, TimeSpan.FromHours(1));
        using var provider = new PolygonSecurityMasterIngestProvider(NullLogger<PolygonSecurityMasterIngestProvider>.Instance, client, limiter);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.FetchAllAsync(ct: deadline.Token));

        handler.Requests.Should().Be(1);
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new TrackingContent(json) };

    private sealed class TrackingContent(string json) : StringContent(json)
    {
        public bool IsDisposed { get; private set; }
        protected override void Dispose(bool disposing) { IsDisposed = true; base.Dispose(disposing); }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public List<TrackingContent> Contents { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = respond(request, ++Requests);
            if (response.Content is TrackingContent content)
                Contents.Add(content);
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task FetchAllAsync_WhenHttpFetchIsCancelled_PropagatesCancellation()
    {
        using var environment = new EnvironmentVariableScope()
            .Set("POLYGON_API_KEY", "test-key")
            .Set("POLYGON__APIKEY", null);
        using var cts = new CancellationTokenSource();
        using var handler = new CancelingHttpMessageHandler(cts);
        using var httpClient = new HttpClient(handler);
        using var provider = new PolygonSecurityMasterIngestProvider(
            NullLogger<PolygonSecurityMasterIngestProvider>.Instance,
            httpClient);

        var fetch = async () => await provider.FetchAllAsync(ct: cts.Token);

        await fetch.Should().ThrowAsync<OperationCanceledException>();
        handler.Requests.Should().Be(1);
    }

    private sealed class CancelingHttpMessageHandler(CancellationTokenSource cancellation) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests++;
            cancellation.Cancel();
            return Task.FromCanceled<HttpResponseMessage>(cancellation.Token);
        }
    }

    private sealed class EnvironmentVariableScope : IDisposable
    {
        private readonly Dictionary<string, string?> _originalValues = new(StringComparer.Ordinal);

        public EnvironmentVariableScope Set(string name, string? value)
        {
            _originalValues.TryAdd(name, Environment.GetEnvironmentVariable(name));
            Environment.SetEnvironmentVariable(name, value);
            return this;
        }

        public void Dispose()
        {
            foreach (var (name, value) in _originalValues)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }
}
