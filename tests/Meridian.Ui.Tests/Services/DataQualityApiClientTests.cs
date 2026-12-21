using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Api.Quality;
using Meridian.Infrastructure.Http;
using Meridian.Ui.Services;
using Meridian.Ui.Services.DataQuality;
using RepairReceipt = Meridian.Contracts.Api.ApiResponse<Meridian.Contracts.Api.Quality.QualityGapRemediationResponse>;

namespace Meridian.Ui.Tests.Services;

public sealed class DataQualityApiClientTests
{
    private static readonly DateOnly Day = new(2026, 4, 28);

    [Theory]
    [InlineData("Trade", "Trade")]
    [InlineData("trades", "Trade")]
    [InlineData("quote", "Quote")]
    public async Task CompareProvidersAsync_ReadsEncodedSourceAgreementForExactUtcDay(string eventType, string expected)
    {
        using var handler = new ReplyHandler(JsonSerializer.Serialize(EmptyAgreement(expected)));
        using var transport = new ApiClientService(new ClientFactory(handler));
        var service = new AdvancedAnalyticsServiceBase(new DataQualityApiClient(transport));

        var result = await service.CompareProvidersAsync(new CrossProviderComparisonOptions
        {
            Symbol = " S&P ",
            Date = Day,
            EventType = eventType
        });

        handler.Method.Should().Be(HttpMethod.Get);
        handler.Path.Should().Be($"/api/quality/source-agreement/S%26P?eventType={expected}&date=2026-04-28");
        result.Success.Should().BeTrue();
        result.Agreement!.Status.Should().Be(SourceAgreementStatuses.NoObservations);
    }

    [Theory]
    [InlineData("OTHER", 28, "Trade")]
    [InlineData("S&P", 27, "Trade")]
    [InlineData("S&P", 28, "Quote")]
    public async Task GetSourceAgreementAsync_RejectsEvidenceFromAnotherScope(string symbol, int day, string eventType)
    {
        var response = EmptyAgreement(eventType) with { Symbol = symbol, UtcDate = new DateOnly(2026, 4, day) };
        using var handler = new ReplyHandler(JsonSerializer.Serialize(response));
        using var transport = new ApiClientService(new ClientFactory(handler));
        var quality = new DataQualityApiClient(transport);

        var result = await quality.GetSourceAgreementAsync("S&P", Day, "Trade");

        result.Should().BeNull();
    }

    [Fact]
    public async Task GetSourceAgreementAsync_RejectsPartialEvidenceEvenWhenScopeMatches()
    {
        using var handler = new ReplyHandler(JsonSerializer.Serialize(EmptyAgreement("Trade")), HttpStatusCode.PartialContent);
        using var transport = new ApiClientService(new ClientFactory(handler));
        var quality = new DataQualityApiClient(transport);
        var result = await quality.GetSourceAgreementAsync("S&P", Day, "Trade");
        result.Should().BeNull();
    }

    [Fact]
    public async Task CompareProvidersAsync_RejectsUnsupportedScopesWithoutBroadeningTheRead()
    {
        using var handler = new ReplyHandler("{}");
        using var transport = new ApiClientService(new ClientFactory(handler));
        var service = new AdvancedAnalyticsServiceBase(new DataQualityApiClient(transport));

        var unsupported = await service.CompareProvidersAsync(new CrossProviderComparisonOptions
        {
            Symbol = "SPY",
            Date = Day,
            EventType = "HistoricalBar"
        });
        var subset = await service.CompareProvidersAsync(new CrossProviderComparisonOptions
        {
            Symbol = "SPY",
            Date = Day,
            Providers = ["Alpaca"]
        });

        unsupported.Success.Should().BeFalse();
        subset.Success.Should().BeFalse();
        handler.Method.Should().BeNull();
    }

    [Theory]
    [InlineData("{\"acknowledged\":true}", true)]
    [InlineData("{\"acknowledged\":false}", false)]
    [InlineData("{}", false)]
    [InlineData("", false)]
    public async Task AcknowledgeAnomalyAsync_RequiresPositiveConfirmationEvenOnHttpSuccess(string reply, bool confirmed)
    {
        using var handler = new ReplyHandler(reply);
        using var transport = new ApiClientService(new ClientFactory(handler));
        var quality = new DataQualityApiClient(transport);

        var result = await quality.AcknowledgeAnomalyAsync("alert 42");

        handler.Method.Should().Be(HttpMethod.Post);
        handler.Path.Should().Be("/api/quality/anomalies/alert%2042/acknowledge");
        handler.OwnsRetries.Should().BeTrue();
        result.Should().Be(confirmed);
    }

    [Fact]
    public async Task AcknowledgeAnomalyAsync_RejectsAnIdFromAnEarlierGenerationWithoutDispatch()
    {
        using var handler = new ReplyHandler("""{"acknowledged":true}""");
        using var transport = new ApiClientService(new ClientFactory(handler));
        var quality = new DataQualityApiClient(transport);
        var original = quality.Configuration;
        transport.Configure("https://other.invalid");
        transport.Configure(original.BaseUrl);

        var result = await quality.AcknowledgeAnomalyAsync(original, "alert 42");

        result.Should().BeFalse();
        handler.Method.Should().BeNull();
    }

    [Fact]
    public void ConfirmedBy_RequiresTheReviewedRevisionIntervalAndCompleteReceipt()
    {
        var from = new DateTimeOffset(2026, 4, 28, 11, 0, 0, TimeSpan.Zero);
        var target = new QualityGapRepairTarget("gap", "XYZ", "synthetic", "v1", from, from.AddMinutes(1));
        var receipt = new QualityGapRemediationResponse(
            "gap", "XYZ", "Completed", "synthetic", Day, Day.AddDays(1), "receipt", "Complete", "v1", from, target.To);

        target.ConfirmedBy(RepairReceipt.Ok(receipt)).Should().BeTrue();
        target.ConfirmedBy(null).Should().BeFalse();
        target.ConfirmedBy(RepairReceipt.Fail("Pending", 202)).Should().BeFalse();
        foreach (var mismatch in new[]
        {
            receipt with { GapId = "different" },
            receipt with { Symbol = "ABC" },
            receipt with { Provider = "different" },
            receipt with { DashboardVersion = "v2" },
            receipt with { GapStart = null },
            receipt with { GapEnd = target.To.AddSeconds(1) },
            receipt with { IdempotencyKey = "" },
            receipt with { Status = "Pending" }
        })
            target.ConfirmedBy(RepairReceipt.Ok(mismatch)).Should().BeFalse();
    }

    [Fact]
    public async Task RequestGapRepairAsync_DoesNotTreatAcceptedAsCompletedOrAllowAutomaticRetries()
    {
        using var handler = new ReplyHandler("{}", HttpStatusCode.Accepted);
        using var transport = new ApiClientService(new ClientFactory(handler));
        var quality = new DataQualityApiClient(transport);

        var response = await quality.RequestGapRepairAsync(quality.Configuration, "S&P", new("gap", "v1"));

        response.Success.Should().BeFalse();
        response.StatusCode.Should().Be(202);
        handler.Method.Should().Be(HttpMethod.Post);
        handler.Path.Should().Be("/api/quality/gaps/S%26P");
        handler.OwnsRetries.Should().BeTrue();
    }

    [Fact]
    public async Task RequestGapRepairAsync_DoesNotDispatchAfterReturningToSameHost()
    {
        using var handler = new ReplyHandler("{}");
        using var transport = new ApiClientService(new ClientFactory(handler));
        var quality = new DataQualityApiClient(transport);
        var original = quality.Configuration;
        transport.Configure("https://other.invalid");
        transport.Configure(original.BaseUrl);

        var response = await quality.RequestGapRepairAsync(original, "XYZ", new("gap", "v1"));

        response.Success.Should().BeFalse();
        handler.Method.Should().BeNull();
    }

    private static SourceAgreementResponse EmptyAgreement(string eventType) => new(
        "S&P", Day, eventType, SourceAgreementStatuses.NoObservations, "No retained observations.",
        0, 0, 0, 0, [], [],
        new SourceAgreementMethodResponse(5, 60, 7, 0.5, 0.5, 10, "Alert", "Equity", "In memory."),
        new DateTimeOffset(2026, 4, 29, 10, 0, 0, TimeSpan.Zero));

    private sealed class ClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class ReplyHandler(string body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }
        public string? Path { get; private set; }
        public bool OwnsRetries { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Method = request.Method;
            Path = request.RequestUri!.PathAndQuery;
            OwnsRetries = request.Options.TryGetValue(SharedResiliencePolicies.ProviderOwnsRetries, out var owns) && owns;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
