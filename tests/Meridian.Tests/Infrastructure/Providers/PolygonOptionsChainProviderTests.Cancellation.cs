using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Collectors;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Instruments.Options;
using Meridian.ProviderSdk;
using Meridian.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class PolygonOptionsChainProviderTests
{
    [Theory]
    [InlineData("expirations")]
    [InlineData("strikes")]
    [InlineData("chain")]
    [InlineData("quote")]
    public async Task Fetch_PreCancelledCaller_PropagatesCancellationWithoutHttp(string kind)
    {
        using var caller = Deadline();
        caller.Cancel();
        using var handler = new Handler((_, _) => Json(Page([])));
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => FetchAsync(Create(http), kind, caller.Token);

        await fetch.Should().ThrowAsync<OperationCanceledException>();
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("expirations")]
    [InlineData("strikes")]
    [InlineData("chain")]
    public async Task PageWalk_CancelledAfterFirstPageRead_PropagatesAndNeverFetchesContinuation(string kind)
    {
        using var caller = Deadline();
        using var handler = PagedHandler(kind, (_, _) =>
        {
            var response = Json(Page([Row(kind)], PagePath(kind) + "?cursor=next"));
            ((TrackingContent)response.Content).OnDispose = caller.Cancel;
            return response;
        });
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => FetchAsync(Create(http), kind, caller.Token);

        await fetch.Should().ThrowAsync<OperationCanceledException>();
        PageRequests(handler, kind).Should().ContainSingle();
        handler.Contents.Should().OnlyContain(content => content.IsDisposed);
    }

    [Theory]
    [InlineData("expirations")]
    [InlineData("strikes")]
    [InlineData("chain")]
    [InlineData("quote")]
    public async Task Fetch_InFlightCallerCancellation_PropagatesThroughHttp(string kind)
    {
        using var deadline = Deadline();
        using var caller = Deadline();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new Handler((_, ct) =>
        {
            entered.TrySetResult();
            return pending.Task.WaitAsync(ct);
        });
        using var http = new HttpClient(handler);
        var task = FetchAsync(Create(http), kind, caller.Token);
        await entered.Task.WaitAsync(deadline.Token);

        caller.Cancel();

        Func<Task> complete = () => task;
        await complete.Should().ThrowAsync<OperationCanceledException>();
        handler.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData("expirations")]
    [InlineData("strikes")]
    [InlineData("chain")]
    [InlineData("quote")]
    public async Task Fetch_TransportTimeoutWithoutCallerCancellation_IsUnavailable(string kind)
    {
        using var timeout = Deadline();
        using var handler = new Handler((_, _) => Task.FromException<HttpResponseMessage>(
            new TaskCanceledException("transport timeout")));
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => FetchAsync(Create(http), kind, timeout.Token);

        var failure = (await fetch.Should().ThrowAsync<OptionsDataUnavailableException>()).Which;
        failure.Outcome.Should().Be(OptionsDataOutcome.Unavailable);
        timeout.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task Fetch_TransportFailureContainingCredential_ExposesOnlySafeReasonCode()
    {
        using var timeout = Deadline();
        using var handler = new Handler((_, _) => Task.FromException<HttpResponseMessage>(
            new HttpRequestException("Failed https://api.polygon.io?apiKey=" + ApiKey)));
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => Create(http).GetExpirationsAsync("ACME", timeout.Token);

        var failure = (await fetch.Should().ThrowAsync<OptionsDataUnavailableException>()).Which;
        failure.ToString().Should().NotContain(ApiKey);
        failure.ToString().Should().NotContain("apiKey=");
        failure.ReasonCode.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task FetchChainSnapshotAsync_PolygonIncompleteRead_UsesExistingFallbackAndCachesOnlyWinner()
    {
        using var timeout = Deadline();
        var snapshotPage = 0;
        using var handler = new Handler((request, _) => Json(request.RequestUri!.AbsolutePath == ReferencePath
            ? Page([Reference()])
            : ++snapshotPage == 1
                ? Page([Snapshot()], SnapshotPath + "?cursor=missing-page")
                : "{\"status\":\"ERROR\",\"results\":[]}"));
        using var http = new HttpClient(handler);
        var polygon = Create(http);
        var fallback = Substitute.For<IOptionsChainProvider>();
        fallback.ProviderId.Returns("fallback");
        fallback.ProviderPriority.Returns(20);
        var winningQuote = new OptionQuote(SourceTime(QuoteNanoseconds), Ticker(),
            new OptionContractSpec("ACME", 100m, Expiry, OptionRight.Call), 4.9m, 10, 5.1m, 20, 101m,
            Source: "fallback");
        var winningChain = new OptionChainSnapshot(SourceTime(QuoteNanoseconds), "ACME", 101m, Expiry,
            [100m], [winningQuote], [], Source: "fallback");
        fallback.GetChainSnapshotAsync("ACME", Expiry, null, Arg.Any<CancellationToken>()).Returns(winningChain);
        var health = Substitute.For<IProviderConnectionHealthSource>();
        health.GetHealthAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => new ProviderConnectionHealthSnapshot(call.ArgAt<string>(0), call.ArgAt<string>(1), true, "healthy"));
        var collector = new OptionDataCollector(new TestMarketEventPublisher());
        var service = new OptionsChainService(collector, NullLogger<OptionsChainService>.Instance, health, [polygon, fallback]);
        var provenance = service.BeginProvenance(tenantId: null, strikeRange: 20);

        var chain = await service.FetchChainSnapshotAsync("ACME", Expiry, null, provenance, timeout.Token);

        chain.Should().BeSameAs(winningChain);
        service.GetCachedChain("ACME", Expiry)!.Source.Should().Be("fallback");
        var polygonEvidence = provenance.Sources.Single(source => source.ProviderId == "polygon");
        polygonEvidence.Unavailable.Should().Be(1);
        polygonEvidence.EmptyResponses.Should().Be(0);
        provenance.FallbackOccurred.Should().BeTrue();
        await fallback.Received(1).GetChainSnapshotAsync("ACME", Expiry, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FetchChainSnapshotAsync_DelayedPolygonObservation_ReachesCollectorAndRouteReceipt()
    {
        using var timeout = Deadline();
        using var handler = Market(Reference(), Snapshot());
        using var http = new HttpClient(handler);
        var polygon = Create(http);
        var health = Substitute.For<IProviderConnectionHealthSource>();
        health.GetHealthAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => new ProviderConnectionHealthSnapshot(call.ArgAt<string>(0), call.ArgAt<string>(1), true, "healthy"));
        var collector = new OptionDataCollector(new TestMarketEventPublisher());
        var service = new OptionsChainService(collector, NullLogger<OptionsChainService>.Instance, health, [polygon]);
        var provenance = service.BeginProvenance(tenantId: null, strikeRange: 20);

        var chain = await service.FetchChainSnapshotAsync("ACME", Expiry, null, provenance, timeout.Token);

        var evidence = provenance.Sources.Should().ContainSingle().Subject;
        evidence.ResponsesWithData.Should().Be(1);
        evidence.StaleResponses.Should().Be(1);
        evidence.StaleResponsesAccepted.Should().Be(1);
        evidence.FeedLabel.Should().Contain("DELAYED");
        evidence.DataSemantics.Should().Be(chain!.Observation!.Provenance.DataSemantics);
        service.GetCachedChain("ACME", Expiry)!.Calls.Single().Observation!.IsDelayed.Should().BeTrue();
    }
}
