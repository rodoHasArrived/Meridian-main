using System.Net;
using FluentAssertions;
using Meridian.Ui.Services;

namespace Meridian.Ui.Tests.Services;

[Collection("ApiClientService singleton serial")]
public sealed class AggregatePortfolioExposurePresentationTests
{
    private const string Snapshot = """
        {
          "positions": [
            {"symbol":"ABC", "totalQuantity":0.000001, "longQuantity":0.000001, "shortQuantity":0,
             "contributions":[{"runId":"a"}, {"runId":"A"}, {"runId":"b"}]}
          ],
          "top5Concentrations":["ABC"],
          "asOf":"2026-11-13T21:36:49-05:00",
          "grossExposure":999, "netExposure":888,
          "grossCostExposure":{"exactValue":"0.0000000000000000000000000123","currency":"JPY",
             "basis":"GrossCostExposure","availability":"Complete","coveredCount":3,"totalCount":3},
          "netCostExposure":{"exactValue":"0.00","currency":"JPY",
             "basis":"NetCostExposure","availability":"Complete","coveredCount":3,"totalCount":3}
        }
        """;

    [Fact]
    public async Task LoadAsync_UsesOneAuthorizedReadExactCostEvidenceAndUtcCalculationTime()
    {
        var requests = new List<string>();
        using var api = new ApiClientService(new Factory(request =>
        {
            requests.Add(request.RequestUri!.PathAndQuery);
            return Json(Snapshot);
        }));

        var read = await AggregatePortfolioExposurePresentation.LoadAsync(api);

        requests.Should().Equal("/api/portfolio/exposure?includePositions=true");
        read.GrossCostText.Should().Be("JPY 0.0000000000000000000000000123");
        read.NetCostText.Should().Be("JPY 0.00");
        read.CalculatedAtText.Should().Be("2026-11-14 02:36:49 UTC");
        read.CoverageText.Should().Contain("3 of 3");
        read.Top5Concentrations.Should().Equal("ABC");
        var position = read.Positions.Should().ContainSingle().Which;
        position.ContributingRuns.Should().Be(2);
        position.TotalQuantity.Should().Be(0.000001m);
        position.TotalUnrealisedPnl.Should().BeNull();
        position.MarkFreshness.Should().BeNull();
    }

    [Theory]
    [InlineData("\"JPY\"", "\"XXX\"", "incomplete")]
    [InlineData("\"JPY\"", "null", "incomplete")]
    [InlineData("\"NetCostExposure\"", "\"MarketValue\"", "incomplete")]
    [InlineData("\"Complete\"", "\"Stale\"", "stale")]
    [InlineData("\"Complete\",\"coveredCount\":3", "\"Partial\",\"coveredCount\":2", "only part")]
    [InlineData("\"a\"", "\"a\"}, {\"runId\":\"c\"", "incomplete")]
    [InlineData("\"asOf\"", "\"missingTime\"", "incomplete")]
    [InlineData("\"grossCostExposure\"", "\"missingGross\"", "incomplete")]
    public async Task LoadAsync_RejectsIncompleteOrIncompatibleEvidenceButKeepsQuantities(
        string before, string after, string reason)
    {
        using var api = new ApiClientService(new Factory(_ => Json(Snapshot.Replace(before, after, StringComparison.Ordinal))));
        var read = await AggregatePortfolioExposurePresentation.LoadAsync(api);

        read.Positions.Should().ContainSingle().Which.TotalQuantity.Should().Be(0.000001m);
        read.CoverageText.Should().Contain(reason);
        AssertNoTotals(read);
    }

    [Fact]
    public async Task LoadAsync_MixedCostCurrencies_ExplainsWhyCoverageDoesNotImplyComparability()
    {
        using var api = new ApiClientService(new Factory(_ => Json("""
            {
              "positions":[{"symbol":"ABC","contributions":[{"runId":"a"},{"runId":"b"}]}],
              "grossCostExposure":{"availability":"Unavailable","coveredCount":2,"totalCount":2,
                "unavailableReason":"Cost currencies differ. No FX conversion was applied."},
              "top5Concentrations":["ABC"]
            }
            """)));
        var read = await AggregatePortfolioExposurePresentation.LoadAsync(api);

        read.CoverageText.Should().Contain("2 of 2").And.Contain("No FX conversion");
        AssertNoTotals(read);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task LoadAsync_LegacyOrUnavailableExposure_ReadsPositionsWithoutMixingResponses(HttpStatusCode status)
    {
        var requests = new List<string>();
        using var api = new ApiClientService(new Factory(request =>
        {
            requests.Add(request.RequestUri!.AbsolutePath);
            return requests.Count == 1
                ? Json(Snapshot.Replace("\"positions\"", "\"unrelatedRows\"", StringComparison.Ordinal), status)
                : Json("""[{"symbol":"NEW","totalQuantity":-2,"contributions":[{}]}]""");
        }));
        var read = await AggregatePortfolioExposurePresentation.LoadAsync(api);

        requests.Should().Equal("/api/portfolio/exposure", "/api/portfolio/aggregate");
        var position = read.Positions.Should().ContainSingle().Which;
        position.Symbol.Should().Be("NEW");
        position.ContributingRuns.Should().BeNull();
        read.CoverageText.Should().Contain("Quantities only");
        AssertNoTotals(read);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "Sign in")]
    [InlineData(HttpStatusCode.Forbidden, "Access denied")]
    [InlineData(HttpStatusCode.InternalServerError, "read failed")]
    public async Task LoadAsync_FailedRead_ClearsEvidenceAndDoesNotRetryAnotherRoute(HttpStatusCode status, string reason)
    {
        var requests = 0;
        using var api = new ApiClientService(new Factory(_ =>
        {
            requests++;
            return Json(Snapshot, status);
        }));
        var read = await AggregatePortfolioExposurePresentation.LoadAsync(api);

        requests.Should().Be(1);
        read.Positions.Should().BeNull();
        read.CoverageText.Should().Contain(reason);
        AssertNoTotals(read);
    }

    [Fact]
    public async Task LoadAsync_RangedSuccessCannotBeTreatedAsTheWholePortfolio()
    {
        using var api = new ApiClientService(new Factory(_ =>
        {
            var reply = Json(Snapshot);
            reply.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(0, 99, 200);
            return reply;
        }));

        var read = await AggregatePortfolioExposurePresentation.LoadAsync(api);
        read.Positions.Should().BeNull();
        AssertNoTotals(read);
    }

    [Fact]
    public async Task LoadAsync_AuthorizedEmptyRead_DiffersFromFailureAndZeroExposure()
    {
        using var api = new ApiClientService(new Factory(_ => Json("""{"positions":[]}""")));

        var read = await AggregatePortfolioExposurePresentation.LoadAsync(api);

        read.Positions.Should().BeEmpty();
        read.CoverageText.Should().Contain("No positions");
        AssertNoTotals(read);
    }

    [Fact]
    public async Task LoadAsync_ReconfiguredClient_DiscardsLateResults()
    {
        Action? change = null;
        using var api = new ApiClientService(new Factory(_ =>
        {
            change!();
            return Json(Snapshot);
        }));
        change = () => api.Configure("https://changed.example");

        var read = await AggregatePortfolioExposurePresentation.LoadAsync(api);

        read.Positions.Should().BeNull();
        read.CoverageText.Should().Contain("Service changed");
        AssertNoTotals(read);
    }

    private static void AssertNoTotals(AggregatePortfolioExposurePresentation read)
    {
        read.GrossCostText.Should().Be("Unavailable");
        read.NetCostText.Should().Be("Unavailable");
        read.CostCurrency.Should().BeNull();
        read.CalculatedAtText.Should().Be("Unavailable");
        read.Top5Concentrations.Should().BeEmpty();
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body) };

    private sealed class Factory(Func<HttpRequestMessage, HttpResponseMessage> send) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(send));
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(send(request));
    }
}
