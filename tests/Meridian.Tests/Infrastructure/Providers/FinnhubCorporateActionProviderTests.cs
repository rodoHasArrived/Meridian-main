using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Finnhub;
using Meridian.Infrastructure.Http;
using Meridian.Tests.TestHelpers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Infrastructure.Providers;

/// <summary>
/// Provider-specific Finnhub corporate-action tests for dividend and split endpoint extraction.
/// </summary>
[Trait("Category", "Unit")]
public sealed class FinnhubCorporateActionProviderTests
{
    private const string ApiKey = "test-finnhub-key";

    private static readonly string DividendsPayload = """
        [
          {
            "symbol": "AAPL",
            "date": "2024-01-03",
            "amount": 0.24,
            "adjustedAmount": 0.24,
            "currency": "usd",
            "declarationDate": "2023-12-15",
            "recordDate": "2024-01-04",
            "payDate": "2024-01-11",
            "freq": "Quarterly"
          },
          {
            "symbol": "AAPL",
            "date": "bad-date",
            "amount": 1.00,
            "currency": "USD"
          },
          {
            "symbol": "AAPL",
            "date": "2024-01-02",
            "amount": 0.00,
            "currency": "USD"
          }
        ]
        """;

    private static readonly string SplitsPayload = """
        [
          {
            "symbol": "AAPL",
            "date": "2024-01-04",
            "fromFactor": 4,
            "toFactor": 1
          },
          {
            "symbol": "AAPL",
            "date": "2024-01-05",
            "fromFactor": 0,
            "toFactor": 1
          },
          {
            "symbol": "AAPL",
            "date": "bad-date",
            "fromFactor": 2,
            "toFactor": 1
          }
        ]
        """;

    [Fact]
    public async Task Scenario_FinnhubCorporateActionEndpoints_ReturnDividendAndSplitCommands()
    {
        var observedRequests = new List<HttpRequestMessage>();
        var securityId = Guid.NewGuid();
        using var handler = new StubHttpMessageHandler(request =>
        {
            observedRequests.Add(request);
            return request.RequestUri!.AbsolutePath switch
            {
                "/api/v1/stock/dividend" => JsonResponse(DividendsPayload),
                "/api/v1/stock/split" => JsonResponse(SplitsPayload),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });
        var provider = CreateSut(handler);
        provider.ReleaseStatus.Should().Be(CorporateActionProviderReleaseStatusDto.ReviewOnly);

        var results = await provider.FetchAsync("aapl", securityId, CancellationToken.None);

        results.Should().HaveCount(2);
        // The 4→1 factor payload is economically a reverse split; the provider maps it to
        // the canonical ReverseStockSplit event type.
        results.Select(result => result.ActionType).Should().Equal("Dividend", "ReverseStockSplit");
        results.Select(result => result.SecurityId).Should().OnlyContain(id => id == securityId);
        results.Select(result => result.SourceProvider).Should().OnlyContain(source => source == "finnhub");

        var dividend = results[0];
        dividend.ExDate.Should().Be(new DateOnly(2024, 1, 3));
        dividend.RecordDate.Should().Be(new DateOnly(2024, 1, 4));
        dividend.PayableDate.Should().Be(new DateOnly(2024, 1, 11));
        dividend.Amount.Should().Be(0.24m);
        dividend.Currency.Should().Be("USD");
        dividend.SplitFromFactor.Should().BeNull();
        dividend.SplitToFactor.Should().BeNull();
        dividend.Description.Should().Be("Finnhub dividend amount; frequency Quarterly.");

        var split = results[1];
        split.ExDate.Should().Be(new DateOnly(2024, 1, 4));
        split.Amount.Should().BeNull();
        split.SplitFromFactor.Should().Be(4m);
        split.SplitToFactor.Should().Be(1m);
        split.Description.Should().Be("Finnhub split factor 4:1.");

        observedRequests.Should().HaveCount(2);
        observedRequests.Select(request => request.RequestUri!.AbsolutePath)
            .Should().Equal("/api/v1/stock/dividend", "/api/v1/stock/split");
        observedRequests.Select(request => request.RequestUri!.GetComponents(UriComponents.Query, UriFormat.Unescaped))
            .Should()
            .OnlyContain(query =>
                query.Contains("symbol=AAPL", StringComparison.Ordinal) &&
                query.Contains("from=2000-01-01", StringComparison.Ordinal) &&
                !query.Contains("token=", StringComparison.Ordinal) && !query.Contains(ApiKey, StringComparison.Ordinal));
        observedRequests.Select(request => request.Headers.GetValues("X-Finnhub-Token").Single())
            .Should().OnlyContain(token => token == ApiKey);
    }

    [Fact]
    public async Task FetchAsync_PenceStaysPence_AndOtherMinorUnitsAreWithheld()
    {
        const string row = """{"symbol":"ACME","date":"2024-01-03","amount":12.5,"adjustedAmount":12.5,"currency":"GBp","declarationDate":"2023-12-15","recordDate":"2024-01-04","payDate":"2024-01-11"}""";

        var pence = await FetchRowsAsync(row, "");
        pence.Actions.Should().ContainSingle().Which.Currency.Should().Be("GBX");

        var cents = await FetchRowsAsync(row.Replace("GBp", "ZAr", StringComparison.Ordinal), "");
        cents.Actions.Should().BeEmpty();
        cents.Failures.Should().Contain(failure => failure.Code == "currency-unsupported");
    }

    [Fact]
    public async Task FetchAsync_WithoutApiKey_ReturnsEmptyWithoutCreatingClient()
    {
        var factory = Substitute.For<IHttpClientFactory>();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FINNHUB_API_KEY"] = string.Empty,
                ["FINNHUB__APIKEY"] = string.Empty,
                ["Backfill:Providers:Finnhub:ApiKey"] = string.Empty,
            })
            .Build();
        var provider = new FinnhubCorporateActionProvider(
            factory,
            configuration,
            NullLogger<FinnhubCorporateActionProvider>.Instance);

        var results = await provider.FetchAsync("AAPL", Guid.NewGuid(), CancellationToken.None);

        results.Should().BeEmpty();
        factory.DidNotReceive().CreateClient(Arg.Any<string>());
    }

    [Fact]
    public async Task FetchAsync_WhenSplitEndpointFails_ReturnsDividendEvidence()
    {
        using var handler = new StubHttpMessageHandler(request =>
            request.RequestUri!.AbsolutePath switch
            {
                "/api/v1/stock/dividend" => JsonResponse(DividendsPayload),
                "/api/v1/stock/split" => new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("upstream unavailable", Encoding.UTF8, "text/plain")
                },
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            });
        var provider = CreateSut(handler);

        var results = await provider.FetchAsync("AAPL", Guid.NewGuid(), CancellationToken.None);

        results.Should().ContainSingle();
        results[0].ActionType.Should().Be("Dividend");
        handler.CallCount.Should().Be(2);
    }

    [Fact]
    public async Task FetchAsync_WhenCancelled_PropagatesCancellation()
    {
        var factory = Substitute.For<IHttpClientFactory>();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FINNHUB_API_KEY"] = ApiKey,
            })
            .Build();
        var provider = new FinnhubCorporateActionProvider(
            factory,
            configuration,
            NullLogger<FinnhubCorporateActionProvider>.Instance);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        Func<Task> act = () => provider.FetchAsync("AAPL", Guid.NewGuid(), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        factory.DidNotReceive().CreateClient(Arg.Any<string>());
    }

    private const string Dividend = """{"symbol":"ACME","date":"2024-01-03","declarationDate":"2023-12-20","amount":0.375,"adjustedAmount":0.125,"paymentDate":"2024-02-10","freq":4,"extra":{"id":17}}""";
    private const string Split = """{"symbol":"ACME","date":"2000-01-01","fromFactor":1,"toFactor":3}""";
    private static readonly DateTimeOffset Observed = new(2024, 1, 4, 18, 0, 0, TimeSpan.Zero);

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Observed;
    }

    [Fact]
    public async Task CompleteHistory_PreservesRawAndTypedEvidenceOnInclusiveBounds()
    {
        var requests = new List<string>();
        using var handler = new StubHttpMessageHandler(request =>
        {
            requests.Add(request.RequestUri!.Query);
            return JsonResponse(request.RequestUri.AbsolutePath.EndsWith("/split", StringComparison.Ordinal)
                ? $"[{Split}]" : $"[{Dividend}]");
        });
        var id = Guid.NewGuid();
        var outcome = await CreateSut(handler).FetchWithOutcomeAsync(" acme ", id);

        outcome.IsComplete.Should().BeTrue();
        outcome.Failures.Should().BeEmpty();
        outcome.Coverage!.Start.Should().Be(new DateOnly(2000, 1, 1));
        outcome.Coverage.End.Should().Be(new DateOnly(2024, 1, 4));
        outcome.Coverage.Types.Should().HaveCount(2).And.OnlyContain(type =>
            type.Status == CorporateActionTypeCoverageStatus.Complete && type.Observations == 1);
        outcome.Coverage.IncludesCompleteRevisionHistory.Should().BeFalse();
        requests.Should().OnlyContain(query => query == "?symbol=ACME&from=2000-01-01&to=2024-01-04");
        outcome.Observations.Select(action => action.ActionType).Should().Equal("StockSplit", "Dividend");
        outcome.Actions.Should().OnlyContain(action => action.SecurityId == id && action.SourceEventId == null
            && action.ReleaseStatus == CorporateActionProviderReleaseStatusDto.ReviewOnly && action.ObservedAtUtc == Observed);
        var split = outcome.Actions[0];
        split.SourceEvidence!.ReportedTerms.Should().Be(new CorporateActionReportedTermsDto("ACME", null, null, null));
        split.SourceEvidence.RawPayloadJson.Should().Be(Split);
        var dividend = outcome.Actions[1];
        dividend.Amount.Should().Be(0.375m);
        dividend.Currency.Should().BeNull();
        dividend.PreserveUnknownCurrency.Should().BeTrue();
        dividend.PayableDate.Should().Be(new DateOnly(2024, 2, 10));
        dividend.Description.Should().Contain("frequency 4");
        dividend.SourceEvidence!.ReportedTerms.Should().Be(
            new CorporateActionReportedTermsDto("ACME", new DateOnly(2023, 12, 20), 0.375m, 0.125m));
        dividend.SourceEvidence.RawPayloadJson.Should().Be(Dividend);
        dividend.SourceEvidence.RawPayloadSha256.Should().Be(Sha256Digest.ComputeUtf8(Dividend));
        using var record = JsonDocument.Parse(Dividend);
        dividend.EvidenceHash.Should().Be(CorporateActionSourceProposalReplayComparer.ComputeSourceContentHash(record.RootElement));
        dividend.EvidenceReference.Should().StartWith("non-authoritative-synthetic://finnhub/");
        JsonSerializer.Serialize(outcome).Should().NotContain(ApiKey);
    }

    [Theory]
    [InlineData(true, "ACME", "ACME.P", "symbol-mismatch")]
    [InlineData(false, "ACME", "OTHER", "symbol-mismatch")]
    [InlineData(true, "ACME", " ", "invalid-record")]
    [InlineData(false, "symbol", "missing", "invalid-record")]
    [InlineData(true, "symbol", "missing", "invalid-record")]
    [InlineData(false, "2000-01-01", "1999-12-31", "outside-window")]
    [InlineData(true, "2024-01-03", "2024-01-05", "outside-window")]
    [InlineData(true, "2023-12-20", "invalid", "invalid-record")]
    [InlineData(true, "2024-02-10", "2024-02-30", "invalid-record")]
    [InlineData(true, "2023-12-20", "2024-02-01", "invalid-record")]
    [InlineData(true, "\"freq\":4", "\"recordDate\":\"2024-02-11\"", "invalid-record")]
    [InlineData(true, "0.125", "-1", "invalid-record")]
    [InlineData(true, "\"freq\":4", "\"recordDate\":\"invalid\"", "invalid-record")]
    [InlineData(true, "\"freq\":4", "\"payDate\":\"2024-02-11\"", "invalid-record")]
    [InlineData(true, "\"freq\":4", "\"Symbol\":\"OTHER\"", "invalid-record")]
    [InlineData(false, "\"toFactor\":3", "\"toFactor\":1", "invalid-record")]
    public async Task InvalidRows_WithholdTheSweepButKeepTheOtherFamilyForReview(
        bool dividend, string before, string after, string code)
    {
        var result = await FetchRowsAsync(dividend ? Dividend.Replace(before, after) : Dividend,
            dividend ? Split : Split.Replace(before, after));

        result.Status.Should().Be(CorporateActionFetchStatus.Partial);
        result.Observations.Should().BeEmpty();
        result.Actions.Should().ContainSingle().Which.ActionType.Should().Be(dividend ? "StockSplit" : "Dividend");
        result.Failures.Should().ContainSingle().Which.Should().Be(
            new CorporateActionFetchFailure(code, Scope: dividend ? "dividends" : "splits"));
        result.Coverage!.Types.Select(t => t.Status).Should().BeEquivalentTo(
            [CorporateActionTypeCoverageStatus.Complete, CorporateActionTypeCoverageStatus.Incomplete]);
    }

    [Fact]
    public async Task ActionOnWindowEnd_IsIncludedAndNativeCaseIsNormalized()
    {
        var outcome = await FetchRowsAsync(Dividend.Replace("2024-01-03", "2024-01-04").Replace("ACME", "acme"), "");

        outcome.Observations.Should().ContainSingle().Which.SourceEvidence!.ReportedTerms!.NativeSymbol.Should().Be("ACME");
    }

    [Fact]
    public async Task CanonicalDuplicates_CollapseWithoutReplacingFirstRawEvidence()
    {
        var equivalent = """{"extra":{"id":17},"date":"2024-01-03","symbol":"ACME","freq":4,"amount":0.3750,"paymentDate":"2024-02-10","adjustedAmount":0.125,"declarationDate":"2023-12-20"}""";
        var outcome = await FetchRowsAsync($"{Dividend},{equivalent}", $"{Split},{Split}");

        outcome.IsComplete.Should().BeTrue();
        outcome.Actions.Should().HaveCount(2);
        outcome.Actions[1].SourceEvidence!.RawPayloadJson.Should().Be(Dividend);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Conflicts_QuarantineEveryVersionRegardlessOfOrder(bool dividend)
    {
        var row = dividend ? Dividend : Split;
        var correction = dividend ? row.Replace("0.125", "0.25") : row.Replace("1,\"toFactor\":3", "3,\"toFactor\":1");
        var versions = $"{row},{correction},{row}";
        var outcome = await FetchRowsAsync(dividend ? versions : "", dividend ? "" : versions);

        outcome.Status.Should().Be(CorporateActionFetchStatus.Partial);
        outcome.Actions.Should().BeEmpty();
        outcome.Failures.Should().ContainSingle().Which.Code.Should().Be("conflicting-records");
        outcome.WithheldObservationCount.Should().Be(2);
        outcome.ConflictingEvidence.Select(evidence => evidence.RawPayloadJson).Should().BeEquivalentTo([row, correction]);
        var reversed = $"{correction},{row}";
        var replay = await FetchRowsAsync(dividend ? reversed : "", dividend ? "" : reversed);
        replay.ConflictingEvidence.Should().Equal(outcome.ConflictingEvidence);
    }

    [Fact]
    public async Task EmptySecurityId_FailsBeforeHttp()
    {
        using var handler = new StubHttpMessageHandler(_ => throw new InvalidOperationException());
        var provider = CreateSut(handler);

        Func<Task> act = () => provider.FetchWithOutcomeAsync("ACME", Guid.Empty);

        await act.Should().ThrowAsync<ArgumentException>();
        handler.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task EchoedCredentials_CannotReachProposalsOrConflictEvidence()
    {
        var echo = Dividend.Replace("17", "[\"echo:test-finnhub-key\"]");
        var unsafeSplit = Split.Replace("\"fromFactor\"", "\"token\":\"secret\",\"fromFactor\"");

        var outcome = await FetchRowsAsync($"{echo},{Dividend}", unsafeSplit);

        outcome.IsComplete.Should().BeFalse();
        outcome.Failures.Should().HaveCount(2).And.OnlyContain(failure => failure.Code == "unsafe-record");
        outcome.ConflictingEvidence.Should().BeEmpty();
        JsonSerializer.Serialize(outcome).Should().NotContain(ApiKey).And.NotContain("secret");
    }

    [Fact]
    public async Task RetainedProjection_CannotBeReplacedBySerializedReviewFields()
    {
        var outcome = await FetchRowsAsync(Dividend, "");
        var evidence = outcome.Actions.Single().SourceEvidence!;
        var json = JsonSerializer.Serialize(evidence);
        var tampered = json.Replace("\"NativeSymbol\":\"ACME\"", "\"NativeSymbol\":\"OTHER\"");

        tampered.Should().NotBe(json);
        var replayed = JsonSerializer.Deserialize<CorporateActionRetainedSourceEvidenceDto>(tampered);
        replayed!.ReportedTerms.Should().Be(evidence.ReportedTerms);
        replayed.RawPayloadJson.Should().Be(Dividend);
    }

    [Fact]
    public async Task CancellationAfterDividend_PreventsSplitRequest()
    {
        using var cancellation = new CancellationTokenSource();
        using var handler = new StubHttpMessageHandler(_ =>
        {
            cancellation.Cancel();
            return JsonResponse("[]");
        });
        var provider = CreateSut(handler);

        Func<Task> act = () => provider.FetchWithOutcomeAsync("ACME", Guid.NewGuid(), cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        handler.CallCount.Should().Be(1);
    }

    private static async Task<CorporateActionFetchResult> FetchRowsAsync(string dividends, string splits)
    {
        using var handler = new StubHttpMessageHandler(request => JsonResponse(
            request.RequestUri!.AbsolutePath.EndsWith("/split", StringComparison.Ordinal)
                ? $"[{splits}]" : $"[{dividends}]"));
        return await CreateSut(handler).FetchWithOutcomeAsync("ACME", Guid.NewGuid());
    }

    internal static FinnhubCorporateActionProvider CreateSut(HttpMessageHandler handler)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        var client = new HttpClient(handler);
        factory.CreateClient(HttpClientNames.FinnhubHistorical).Returns(client);

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FINNHUB_API_KEY"] = ApiKey,
            })
            .Build();

        return new FinnhubCorporateActionProvider(
            factory,
            configuration,
            NullLogger<FinnhubCorporateActionProvider>.Instance, timeProvider: new FixedClock());
    }

    private static HttpResponseMessage JsonResponse(string json)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }
}
