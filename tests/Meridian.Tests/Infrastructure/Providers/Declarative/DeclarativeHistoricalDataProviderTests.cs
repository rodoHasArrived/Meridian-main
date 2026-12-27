using System.Net;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Exceptions;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Declarative;
using Xunit;
using static Meridian.Tests.Infrastructure.Providers.Declarative.DeclarativeConnectorFixtures;

namespace Meridian.Tests.Infrastructure.Providers.Declarative;

/// <summary>
/// Capability conformance for a configuration-only historical-bar provider: request construction,
/// financial admission rules, provenance, isolation and resource bounds.
/// </summary>
public sealed class DeclarativeHistoricalDataProviderTests
{
    private static readonly DateOnly From = new(2026, 1, 5);
    private static readonly DateOnly To = new(2026, 1, 9);

    [Fact]
    public async Task PreviouslyUnknownProvider_AdmitsBarsWithDeclaredBasisSourceAndProvenance()
    {
        using var handler = StubHandler.Json(GoodPage);
        using var runtime = Runtime(handler, ("acme-api-key", "secret-a"));
        using var provider = Activate(runtime, Instance("acme-us"));

        var acquisition = await provider.AcquireAsync("aapl", From, To);

        acquisition.Outcome.Should().Be("complete");
        acquisition.Bars.Should().HaveCount(2);
        var bar = acquisition.Bars[0];
        bar.Symbol.Should().Be("aapl");
        bar.SessionDate.Should().Be(From);
        (bar.Open, bar.High, bar.Low, bar.Close, bar.Volume).Should().Be((100.0m, 102.5m, 99.5m, 101.25m, 1_000_000L));
        bar.Source.Should().Be("acme-us");
        bar.PriceBasis.Should().Be(HistoricalPriceBasis.Raw);
        bar.IsAdjusted.Should().BeFalse();

        acquisition.Provenance.Should().BeEquivalentTo(new
        {
            InstanceId = "acme-us",
            ConnectorId = "acme-prices",
            ConnectorVersion = "1.0.0",
            Environment = "production",
            BaseHost = "api.acme.example",
            PriceBasis = HistoricalPriceBasis.Raw,
            Currency = "USD"
        });
        acquisition.Provenance.DefinitionRevision.Should().StartWith("sha256:");
        provider.LastAcquisition.Should().BeSameAs(acquisition);
        provider.CoverageFeed.Should().Be("declarative:raw");

        var request = handler.Requests.Should().ContainSingle().Subject;
        request.Uri.ToString().Should().Be("https://api.acme.example/v1/prices/AAPL?start=2026-01-05&end=2026-01-09&interval=1d");
        request.Authorization.Should().Be("Bearer secret-a");
    }

    [Fact]
    public async Task TwoInstancesOfOneProvider_KeepIndependentCredentialsHostsAndIdentities()
    {
        using var handler = StubHandler.Json(GoodPage);
        using var runtime = Runtime(handler, ("acme-key-us", "secret-us"), ("acme-key-eu", "secret-eu"));
        using var us = Activate(runtime, Instance("acme-us", "acme-key-us"));
        using var eu = Activate(runtime, Instance("acme-eu", "acme-key-eu", environment: "sandbox",
            baseUrlOverride: "https://sandbox.acme.example"));

        var usBars = await us.GetDailyBarsAsync("AAPL", From, To);
        var euBars = await eu.GetDailyBarsAsync("AAPL", From, To);

        usBars.Should().OnlyContain(b => b.Source == "acme-us");
        euBars.Should().OnlyContain(b => b.Source == "acme-eu");
        var requests = handler.Requests.ToArray();
        requests[0].Should().Match<(Uri Uri, string? Authorization)>(r => r.Uri.Host == "api.acme.example" && r.Authorization == "Bearer secret-us");
        requests[1].Should().Match<(Uri Uri, string? Authorization)>(r => r.Uri.Host == "sandbox.acme.example" && r.Authorization == "Bearer secret-eu");
        us.Provenance.InstanceRevision.Should().NotBe(eu.Provenance.InstanceRevision);
        us.Provenance.DefinitionRevision.Should().Be(eu.Provenance.DefinitionRevision);
        eu.Provenance.Environment.Should().Be("sandbox");
    }

    [Fact]
    public async Task MissingOrNullFields_AreRejectedAndNeverBecomeZero()
    {
        var page = Page(null,
            Row("2026-01-05", 100m, 101m, 99m, 100.5m, 500),
            Row("2026-01-06", 100m, 101m, 99m, 100.5m, "null-volume").Replace("\"null-volume\"", "null"),
            Row("2026-01-07", 100m, 101m, 99m, 100.5m, 500).Replace(",\"c\":100.5", string.Empty),
            Row("2026-01-08", "n/a", 101m, 99m, 100.5m, 500));
        using var handler = StubHandler.Json(page);
        using var runtime = Runtime(handler, ("acme-api-key", "k"));
        using var provider = Activate(runtime, Instance("acme-us"));

        var acquisition = await provider.AcquireAsync("AAPL", From, To);

        acquisition.Outcome.Should().Be("partial");
        acquisition.Bars.Should().ContainSingle().Which.SessionDate.Should().Be(From);
        acquisition.Bars.Should().NotContain(b => b.Volume == 0 || b.Close == 0);
        acquisition.Rejections.Select(r => (r.SessionDate, r.Code)).Should().Equal(
            (new DateOnly(2026, 1, 6), "missing-field"),
            (new DateOnly(2026, 1, 7), "missing-field"),
            (new DateOnly(2026, 1, 8), "non-numeric"));
    }

    [Fact]
    public async Task InconsistentPricesAndFractionalVolume_AreRejected()
    {
        var page = Page(null,
            Row("2026-01-05", 100m, 99m, 101m, 100m, 10),
            Row("2026-01-06", -1m, 101m, 99m, 100m, 10),
            Row("2026-01-07", 100m, 101m, 99m, 100m, 10.5m),
            Row("2026-01-08", 100m, 101m, 99m, 100m, 10));
        using var handler = StubHandler.Json(page);
        using var runtime = Runtime(handler, ("acme-api-key", "k"));
        using var provider = Activate(runtime, Instance("acme-us"));

        var acquisition = await provider.AcquireAsync("AAPL", From, To);

        acquisition.Bars.Should().ContainSingle().Which.SessionDate.Should().Be(new DateOnly(2026, 1, 8));
        acquisition.Rejections.Select(r => r.Code).Should().Equal("ohlc-inconsistent", "non-positive-price", "invalid-volume");
    }

    [Fact]
    public async Task RowsForAnotherInstrumentOrCurrency_AreRejected()
    {
        var page = Page(null,
            Row("2026-01-05", 100m, 101m, 99m, 100m, 10, ticker: "MSFT"),
            Row("2026-01-06", 100m, 101m, 99m, 100m, 10, ccy: "EUR"),
            Row("2026-01-07", 100m, 101m, 99m, 100m, 10));
        using var handler = StubHandler.Json(page);
        using var runtime = Runtime(handler, ("acme-api-key", "k"));
        using var provider = Activate(runtime, Instance("acme-us"));

        var acquisition = await provider.AcquireAsync("AAPL", From, To);

        acquisition.Bars.Should().ContainSingle().Which.SessionDate.Should().Be(new DateOnly(2026, 1, 7));
        acquisition.Rejections.Select(r => r.Code).Should().Equal("instrument-mismatch", "currency-mismatch");
    }

    [Fact]
    public async Task ARowInCents_DoesNotMatchADollarDeclaration()
    {
        var page = Page(null,
            Row("2026-01-06", 10_000m, 10_100m, 9_900m, 10_000m, 10, ccy: "USd"),
            Row("2026-01-07", 100m, 101m, 99m, 100m, 10, ccy: "usd"));
        using var handler = StubHandler.Json(page);
        using var runtime = Runtime(handler, ("acme-api-key", "k"));
        using var provider = Activate(runtime, Instance("acme-us"));

        var acquisition = await provider.AcquireAsync("AAPL", From, To);

        acquisition.Bars.Should().ContainSingle().Which.SessionDate.Should().Be(new DateOnly(2026, 1, 7));
        acquisition.Rejections.Should().ContainSingle().Which.Code.Should().Be("currency-mismatch");
    }

    [Fact]
    public async Task ResponseWithOnlyForeignInstrumentRows_FailsSoAnotherProviderCanBeTried()
    {
        using var handler = StubHandler.Json(Page(null, Row("2026-01-05", 100m, 101m, 99m, 100m, 10, ticker: "MSFT")));
        using var runtime = Runtime(handler, ("acme-api-key", "k"));
        using var provider = Activate(runtime, Instance("acme-us"));

        var act = () => provider.GetDailyBarsAsync("AAPL", From, To);

        var thrown = await act.Should().ThrowAsync<DeclarativeResponseRejectedException>();
        thrown.Which.Acquisition!.Rejections.Should().ContainSingle(r => r.Code == "instrument-mismatch");
        provider.LastAcquisition!.Bars.Should().BeEmpty();
    }

    [Fact]
    public async Task IdenticalDuplicatesCollapse_AndConflictingDuplicatesAreAllRejected()
    {
        var page = Page(null,
            Row("2026-01-05", 100m, 101m, 99m, 100m, 10),
            Row("2026-01-05", 100m, 101m, 99m, 100m, 10),
            Row("2026-01-06", 100m, 101m, 99m, 100m, 10),
            Row("2026-01-06", 100m, 101m, 99m, 100.5m, 10));
        using var handler = StubHandler.Json(page);
        using var runtime = Runtime(handler, ("acme-api-key", "k"));
        using var provider = Activate(runtime, Instance("acme-us"));

        var acquisition = await provider.AcquireAsync("AAPL", From, To);

        acquisition.Bars.Should().ContainSingle().Which.SessionDate.Should().Be(From);
        acquisition.DuplicateRowsCollapsed.Should().Be(1);
        acquisition.Rejections.Should().HaveCount(2).And.OnlyContain(r => r.Code == "conflicting-duplicate");
    }

    [Theory]
    [InlineData("this is not json")]
    [InlineData("{\"error\":\"upstream schema changed\"}")]
    [InlineData("{\"data\":{\"not\":\"an array\"}}")]
    public async Task MalformedResponse_IsRejectedWithEvidence(string body)
    {
        using var handler = StubHandler.Json(body);
        using var runtime = Runtime(handler, ("acme-api-key", "k"));
        using var provider = Activate(runtime, Instance("acme-us"));

        var act = () => provider.GetDailyBarsAsync("AAPL", From, To);

        await act.Should().ThrowAsync<DeclarativeResponseRejectedException>();
        provider.LastAcquisition!.Rejections.Should().ContainSingle(r => r.Code == "malformed-response");
    }

    [Fact]
    public async Task EmptyDataset_IsAnExplicitEmptyOutcome()
    {
        using var handler = StubHandler.Json(Page(null));
        using var runtime = Runtime(handler, ("acme-api-key", "k"));
        using var provider = Activate(runtime, Instance("acme-us"));

        var acquisition = await provider.AcquireAsync("AAPL", From, To);

        acquisition.Outcome.Should().Be("empty");
        acquisition.Bars.Should().BeEmpty();
    }

    [Fact]
    public async Task CursorPagination_SendsCursorAsQueryParameter_AndStopsAtMaxPages()
    {
        var pageIndex = 0;
        using var handler = new StubHandler(_ =>
        {
            var n = Interlocked.Increment(ref pageIndex);
            return StubHandler.Ok(Page($"cursor-{n}", Row($"2026-01-{n + 4:00}", 100m, 101m, 99m, 100m, 10)));
        });
        using var runtime = Runtime(handler, ("acme-api-key", "k"));
        using var provider = Activate(runtime, Instance("acme-us"));

        await FluentActions.Awaiting(() => provider.GetDailyBarsAsync("AAPL", From, new DateOnly(2026, 1, 31)))
            .Should().ThrowAsync<DeclarativeResponseRejectedException>();
        var acquisition = provider.LastAcquisition!;

        acquisition.PagesRequested.Should().Be(5, "the definition bounds pagination at five pages");
        acquisition.Bars.Should().BeEmpty();
        acquisition.Rejections.Should().ContainSingle(r => r.Code == "page-limit");
        handler.Requests.Skip(1).Select(r => r.Uri.Query).Should().OnlyContain(q => q.Contains("cursor=cursor-"));
        handler.Requests.Should().OnlyContain(r => r.Uri.Host == "api.acme.example");
    }

    [Fact]
    public async Task AggregateByteLimit_RejectsBeforeAdmittingAnyOfTheResponsePages()
    {
        var definition = AcmeDefinition.Replace("\"schemaVersion\": 1",
            "\"schemaVersion\": 1, \"maxResponseBytes\": 33554432", StringComparison.Ordinal);
        var index = 0;
        var padding = new string(' ', 22 * 1024 * 1024);
        using var handler = new StubHandler(_ => StubHandler.Ok(
            Page((++index).ToString(System.Globalization.CultureInfo.InvariantCulture)) + padding));
        using var runtime = Runtime(handler, ("acme-api-key", "k"));
        var (providers, _) = runtime.CreateProviders([Instance("acme-us")],
            readDefinition: Definitions(("acme.json", definition)));
        using var provider = providers.Single();

        await FluentActions.Awaiting(() => provider.GetDailyBarsAsync("AAPL", From, To))
            .Should().ThrowAsync<DeclarativeResponseRejectedException>();

        provider.LastAcquisition!.PagesRequested.Should().Be(3);
        provider.LastAcquisition.Rejections.Should().ContainSingle(r => r.Code == "acquisition-byte-limit");
        provider.LastAcquisition.Outcome.Should().Be("rejected");
    }

    [Fact]
    public async Task AggregateRowLimit_AppliesAcrossIndividuallyPermittedPages()
    {
        var rows = string.Join(",", Enumerable.Repeat("null", 125_001));
        using var handler = new StubHandler(request => StubHandler.Ok(
            Page(request.RequestUri!.Query.Contains("cursor=", StringComparison.Ordinal) ? null : "second", rows)));
        using var runtime = Runtime(handler, ("acme-api-key", "k"));
        using var provider = Activate(runtime, Instance("acme-us"));

        await FluentActions.Awaiting(() => provider.GetDailyBarsAsync("AAPL", From, To))
            .Should().ThrowAsync<DeclarativeResponseRejectedException>();

        var acquisition = provider.LastAcquisition!;
        acquisition.Outcome.Should().Be("rejected");
        acquisition.Rejections.Should().ContainSingle(r => r.Code == "acquisition-row-limit");
        acquisition.RowsReceived.Should().Be(250_002);
        acquisition.Bars.Should().BeEmpty();
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../admin")]
    [InlineData("AAPL?x=1")]
    public async Task SymbolsThatCouldEscapeTheEndpoint_AreRefusedBeforeAnyRequest(string symbol)
    {
        using var handler = StubHandler.Json(GoodPage);
        using var runtime = Runtime(handler, ("acme-api-key", "k"));
        using var provider = Activate(runtime, Instance("acme-us"));

        var act = () => provider.GetDailyBarsAsync(symbol, From, To);

        await act.Should().ThrowAsync<ArgumentException>();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task SymbolValuesAreUrlEncoded()
    {
        using var handler = StubHandler.Json(Page(null));
        using var runtime = Runtime(handler, ("acme-api-key", "k"));
        using var provider = Activate(runtime, Instance("acme-us"));

        await provider.AcquireAsync("BRK B", From, To);

        handler.Requests.Single().Uri.AbsoluteUri.Should().Contain("/v1/prices/BRK%20B?");
    }

    [Fact]
    public async Task LiteralQueryText_CannotInjectAdditionalParameters()
    {
        var definition = AcmeDefinition.Replace("\"interval\": \"1d\"", "\"interval\": \"1d&admin=true\"");
        using var handler = StubHandler.Json(Page(null));
        using var runtime = Runtime(handler, ("acme-api-key", "k"));
        var (providers, _) = runtime.CreateProviders([Instance("acme-q")], readDefinition: Definitions(("acme.json", definition)));
        using var provider = providers.Single();

        await provider.AcquireAsync("AAPL", From, To);

        handler.Requests.Single().Uri.Query.Should().EndWith("&interval=1d%26admin%3Dtrue");
    }

    [Fact]
    public async Task Redirect_IsNotFollowed()
    {
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri("https://169.254.169.254/latest/meta-data") }
        });
        using var runtime = Runtime(handler, ("acme-api-key", "k"));
        using var provider = Activate(runtime, Instance("acme-us"));

        var act = () => provider.GetDailyBarsAsync("AAPL", From, To);

        await act.Should().ThrowAsync<DeclarativeResponseRejectedException>().WithMessage("*redirect*");
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task AuthenticationFailure_IsReportedWithoutTheSecret_AndDoesNotAffectAnotherInstance()
    {
        using var handler = new StubHandler(r => r.Headers.Authorization?.Parameter == "revoked"
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
            : StubHandler.Ok(GoodPage));
        using var runtime = Runtime(handler, ("key-a", "revoked"), ("key-b", "valid"));
        using var broken = Activate(runtime, Instance("acme-a", "key-a"));
        using var healthy = Activate(runtime, Instance("acme-b", "key-b"));

        var act = () => broken.GetDailyBarsAsync("AAPL", From, To);

        (await act.Should().ThrowAsync<UnauthorizedAccessException>()).Which.Message.Should()
            .Contain("key-a").And.NotContain("revoked");
        (await healthy.GetDailyBarsAsync("AAPL", From, To)).Should().HaveCount(2);
    }

    [Fact]
    public async Task VendorThrottle_SurfacesAsRateLimitException()
    {
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Headers = { RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30)) }
        });
        using var runtime = Runtime(handler, ("acme-api-key", "k"));
        using var provider = Activate(runtime, Instance("acme-us"));

        var act = () => provider.GetDailyBarsAsync("AAPL", From, To);

        await act.Should().ThrowAsync<RateLimitException>();
    }

    [Fact]
    public async Task Cancellation_PropagatesAndReleasesTheSharedConcurrencySlot()
    {
        var hang = true;
        using var handler = new StubHandler(async (_, ct) =>
        {
            if (Volatile.Read(ref hang))
                await Task.Delay(Timeout.Infinite, ct);
            return StubHandler.Ok(GoodPage);
        });
        using var runtime = Runtime(handler, ("acme-api-key", "k"));
        using var provider = Activate(runtime, Instance("acme-us"));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var act = () => provider.GetDailyBarsAsync("AAPL", From, To, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        Volatile.Write(ref hang, false);
        // All four slots of the shared gate are free again: four concurrent requests complete.
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => provider.GetDailyBarsAsync("AAPL", From, To)))
            .WaitAsync(TimeSpan.FromSeconds(10));
        results.Should().OnlyContain(r => r.Count == 2);
    }

    [Fact]
    public async Task ConcurrencyGate_IsSharedAcrossInstancesOfOneProvider()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new StubHandler(async (_, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return StubHandler.Ok(GoodPage);
        });
        using var runtime = Runtime(handler, ("key-a", "a"), ("key-b", "b"));
        var providers = Enumerable.Range(0, 3)
            .Select(i => Activate(runtime, Instance($"acme-{i}", i % 2 == 0 ? "key-a" : "key-b")))
            .ToArray();

        var calls = providers.SelectMany(p => Enumerable.Range(0, 4).Select(_ => p.GetDailyBarsAsync("AAPL", From, To))).ToArray();
        await Task.Delay(300);
        handler.MaxInFlight.Should().Be(4, "the definition allows four in-flight requests across all instances");
        release.SetResult();
        (await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(10))).Should().HaveCount(12);
        handler.MaxInFlight.Should().Be(4);
        foreach (var provider in providers)
            provider.Dispose();
    }

    [Fact]
    public async Task SharedCredentialBudget_ThrottlesInstancesThatPresentTheSameSecret()
    {
        var definition = AcmeDefinition.Replace("\"requests\": 1000, \"windowSeconds\": 60", "\"requests\": 1, \"windowSeconds\": 3600");
        using var handler = StubHandler.Json(GoodPage);
        using var runtime = Runtime(handler, ("key-shared", "same"), ("key-other", "other"));
        var report = runtime.CreateProviders(
            [Instance("acme-1", "key-shared"), Instance("acme-2", "key-shared"), Instance("acme-3", "key-other")],
            readDefinition: Definitions(("acme.json", definition)));
        var byId = report.Providers.ToDictionary(p => p.Name);

        (await byId["acme-1"].GetDailyBarsAsync("AAPL", From, To)).Should().HaveCount(2);
        (await byId["acme-3"].GetDailyBarsAsync("AAPL", From, To)).Should().HaveCount(2, "a different credential has its own budget");
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var throttled = () => byId["acme-2"].GetDailyBarsAsync("AAPL", From, To, cts.Token);
        await throttled.Should().ThrowAsync<OperationCanceledException>("the shared budget is exhausted until the window rolls");
        handler.Requests.Should().HaveCount(2);
        foreach (var provider in report.Providers)
            provider.Dispose();
    }

    [Fact]
    public async Task QueryAuthentication_AppendsSecretOnlyOnTheWire()
    {
        var definition = AcmeDefinition.Replace("\"type\": \"bearer\"", "\"type\": \"query\", \"name\": \"key\"");
        using var handler = StubHandler.Json(GoodPage);
        using var runtime = Runtime(handler, ("acme-api-key", "s3cr3t"));
        var (providers, report) = runtime.CreateProviders([Instance("acme-q")], readDefinition: Definitions(("acme.json", definition)));
        report.Failures.Should().BeEmpty();
        using var provider = providers.Single();

        var acquisition = await provider.AcquireAsync("AAPL", From, To);

        handler.Requests.Single().Uri.Query.Should().EndWith("&key=s3cr3t");
        handler.Requests.Single().Authorization.Should().BeNull();
        acquisition.Provenance.ToString().Should().NotContain("s3cr3t");
    }

    [Fact]
    public async Task UnixSecondsTimestamps_AreConvertedToTheExchangeSessionDate()
    {
        var definition = AcmeDefinition.Replace(
            "\"timestampMeaning\": \"sessionDate\"",
            "\"timestampMeaning\": \"unixSeconds\", \"exchangeTimeZone\": \"America/New_York\"");
        // 2026-01-06T02:00:00Z is still 2026-01-05 in New York.
        var page = Page(null, Row("1767664800", 100m, 101m, 99m, 100m, 10).Replace("\"1767664800\"", "1767664800"));
        using var handler = StubHandler.Json(page);
        using var runtime = Runtime(handler, ("acme-api-key", "k"));
        var (providers, _) = runtime.CreateProviders([Instance("acme-ts")], readDefinition: Definitions(("acme.json", definition)));
        using var provider = providers.Single();

        var bars = await provider.GetDailyBarsAsync("AAPL", From, To);

        bars.Should().ContainSingle().Which.SessionDate.Should().Be(new DateOnly(2026, 1, 5));
    }

    private static DeclarativeHistoricalDataProvider Activate(DeclarativeConnectorRuntime runtime, Meridian.Core.Config.DeclarativeConnectorInstanceConfig instance)
    {
        var report = runtime.Discover([instance], Definitions(("acme.json", AcmeDefinition)));
        report.Failures.Should().BeEmpty();
        var provider = runtime.Activate(report.Instances.Single(), out var failure);
        failure.Should().BeNull();
        return provider!;
    }
}
