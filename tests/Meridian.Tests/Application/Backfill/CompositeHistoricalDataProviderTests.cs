using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using Meridian.Core.Exceptions;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Storage.Archival;
using Meridian.Tests.TestHelpers;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;
using DomainAggregateTimeframe = Meridian.Domain.Models.AggregateTimeframe;

namespace Meridian.Tests.Application.Backfill;

public sealed class CompositeHistoricalDataProviderTests : IDisposable
{
    private readonly List<IHistoricalDataProvider> _mockProviders = new();

    public void Dispose()
    {
        // Nothing to dispose; mocks don't hold resources.
    }

    [Fact]
    public void Constructor_WithNoProviders_ThrowsArgumentException()
    {
        var act = () => new CompositeHistoricalDataProvider(
            Array.Empty<IHistoricalDataProvider>());

        act.Should().Throw<ArgumentException>()
            .WithParameterName("providers");
    }

    [Fact]
    public void Name_ReturnsComposite()
    {
        using var composite = CreateComposite(CreateMockProvider("p1", priority: 1));

        composite.Name.Should().Be("composite");
    }

    [Fact]
    public void Capabilities_AggregatesFromAllProviders()
    {
        var p1 = CreateMockProvider("p1", priority: 1);
        p1.Capabilities.Returns(new HistoricalDataCapabilities
        {
            AdjustedPrices = true,
            Intraday = false,
            SupportedMarkets = new[] { "US" }
        });

        var p2 = CreateMockProvider("p2", priority: 2);
        p2.Capabilities.Returns(new HistoricalDataCapabilities
        {
            AdjustedPrices = false,
            Intraday = true,
            SupportedMarkets = new[] { "UK" }
        });

        using var composite = CreateComposite(p1, p2);

        composite.Capabilities.AdjustedPrices.Should().BeTrue("p1 supports it");
        composite.Capabilities.Intraday.Should().BeTrue("p2 supports it");
        composite.Capabilities.SupportedMarkets.Should().Contain("US").And.Contain("UK");
    }

    [Fact]
    public async Task GetDailyBarsAsync_ReturnsDataFromFirstSuccessfulProvider()
    {
        var bars = CreateBars("SPY", 5);

        var p1 = CreateMockProvider("p1", priority: 1);
        p1.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(bars);

        var p2 = CreateMockProvider("p2", priority: 2);

        using var composite = CreateComposite(p1, p2);

        var result = await composite.GetDailyBarsAsync("SPY", null, null);

        result.Should().HaveCount(5);
        _ = p2.DidNotReceive().GetDailyBarsAsync(Arg.Any<string>(), Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetDailyBarsAsync_FailsOverToNextProvider()
    {
        var bars = CreateBars("SPY", 3);

        var p1 = CreateMockProvider("p1", priority: 1);
        p1.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new Exception("Connection failed"));

        var p2 = CreateMockProvider("p2", priority: 2);
        p2.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(bars);

        using var composite = CreateComposite(p1, p2);

        var result = await composite.GetDailyBarsAsync("SPY", null, null);

        result.Should().HaveCount(3);
    }

    [Fact]
    public async Task GetDailyBarsAsync_ProviderHttpTimeout_FailsOverToNextProvider()
    {
        // HttpClient reports its own timeout as TaskCanceledException while the caller's
        // token is still live. That is a provider failure, not a caller cancellation.
        var bars = CreateBars("SPY", 3);

        var p1 = CreateMockProvider("p1", priority: 1);
        p1.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"));

        var p2 = CreateMockProvider("p2", priority: 2);
        p2.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(bars);

        using var composite = CreateComposite(p1, p2);

        var result = await composite.GetDailyBarsAsync("SPY", null, null);

        result.Should().HaveCount(3);
    }

    [Fact]
    public async Task GetAdjustedDailyBarsAsync_ProviderHttpTimeout_FailsOverToNextProvider()
    {
        var p1 = CreateMockProvider("p1", priority: 1);
        p1.Capabilities.Returns(new HistoricalDataCapabilities { AdjustedPrices = true });
        p1.GetAdjustedDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"));

        var p2 = CreateMockProvider("p2", priority: 2);
        p2.Capabilities.Returns(new HistoricalDataCapabilities { AdjustedPrices = true });
        p2.GetAdjustedDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(new[]
            {
                new AdjustedHistoricalBar("SPY", new DateOnly(2026, 1, 2), 100m, 101m, 99m, 100.5m, 1_000, "p2")
            });

        using var composite = CreateComposite(p1, p2);

        var result = await composite.GetAdjustedDailyBarsAsync("SPY", null, null);

        result.Should().ContainSingle();
    }

    [Fact]
    public async Task GetDailyBarsAsync_ThrowsAggregateException_WhenAllProvidersFail()
    {
        var p1 = CreateMockProvider("p1", priority: 1);
        p1.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new Exception("p1 failed"));

        var p2 = CreateMockProvider("p2", priority: 2);
        p2.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new Exception("p2 failed"));

        using var composite = CreateComposite(p1, p2);

        var act = () => composite.GetDailyBarsAsync("SPY", null, null);

        await act.Should().ThrowAsync<AggregateException>()
            .WithMessage("*All providers failed*");
    }

    [Fact]
    public async Task GetDailyBarsAsync_SkipsProviderReturningEmptyResults()
    {
        var bars = CreateBars("SPY", 2);

        var p1 = CreateMockProvider("p1", priority: 1);
        p1.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<HistoricalBar>());

        var p2 = CreateMockProvider("p2", priority: 2);
        p2.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(bars);

        using var composite = CreateComposite(p1, p2);

        var result = await composite.GetDailyBarsAsync("SPY", null, null);

        result.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetDailyBarsAsync_WithEmptySymbol_ThrowsArgumentException()
    {
        var p1 = CreateMockProvider("p1", priority: 1);
        using var composite = CreateComposite(p1);

        var act = () => composite.GetDailyBarsAsync("", null, null);

        await act.Should().ThrowAsync<ArgumentException>()
            .WithParameterName("symbol");
    }

    [Fact]
    public async Task GetDailyBarsAsync_PropagatsCancellation()
    {
        var p1 = CreateMockProvider("p1", priority: 1);
        p1.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var ct = callInfo.ArgAt<CancellationToken>(3);
                ct.ThrowIfCancellationRequested();
                return Task.FromResult<IReadOnlyList<HistoricalBar>>(Array.Empty<HistoricalBar>());
            });

        using var composite = CreateComposite(p1);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => composite.GetDailyBarsAsync("SPY", null, null, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task GetDailyBarsAsync_ReturnsEmptyList_WhenNoDataFound()
    {
        var p1 = CreateMockProvider("p1", priority: 1);
        p1.GetDailyBarsAsync("XYZ", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<HistoricalBar>());

        using var composite = CreateComposite(p1);

        var result = await composite.GetDailyBarsAsync("XYZ", null, null);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetDailyBarsAsync_AllProvidersInBackoff_ThrowsInsteadOfReportingNoData()
    {
        var provider = CreateMockProvider("p1", priority: 1);
        provider.GetDailyBarsAsync("SPY", null, null, Arg.Any<CancellationToken>())
            .ThrowsAsync(new DataProviderException("Connection failed", provider: "p1"));
        using var composite = CreateComposite(provider);
        await Assert.ThrowsAsync<AggregateException>(() => composite.GetDailyBarsAsync("SPY", null, null));

        var failure = await Assert.ThrowsAsync<AggregateException>(() => composite.GetDailyBarsAsync("SPY", null, null));

        failure.InnerExceptions.Should().ContainSingle()
            .Which.Should().BeOfType<DataProviderException>()
            .Which.Provider.Should().Be("p1");
        failure.Message.Should().Contain("coverage was not checked");
        _ = provider.Received(1).GetDailyBarsAsync("SPY", null, null, Arg.Any<CancellationToken>());
        var observations = composite.ProgressTracker.GetSnapshot().RecentProviderAttempts!;
        observations.Should().Contain(p => p.CurrentStatus == "skipped-backoff" && p.Error != null);
        observations.Should().NotContain(p => p.Provider == "composite" && p.CurrentStatus == "no-data");
    }

    [Fact]
    public async Task GetDailyBarsAsync_EmptyProviderAndUnavailableProvider_DoesNotConfirmEmptyCoverage()
    {
        var unavailable = CreateMockProvider("p1", priority: 1);
        unavailable.GetDailyBarsAsync("SPY", null, null, Arg.Any<CancellationToken>())
            .ThrowsAsync(new DataProviderException("Connection failed", provider: "p1"));
        var empty = CreateMockProvider("p2", priority: 2);
        empty.GetDailyBarsAsync("SPY", null, null, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<HistoricalBar>());
        using var composite = CreateComposite(unavailable, empty);
        await Assert.ThrowsAsync<AggregateException>(() => composite.GetDailyBarsAsync("SPY", null, null));

        var failure = await Assert.ThrowsAsync<AggregateException>(() => composite.GetDailyBarsAsync("SPY", null, null));

        failure.Message.Should().Contain("coverage was not checked");
        _ = empty.Received(2).GetDailyBarsAsync("SPY", null, null, Arg.Any<CancellationToken>());
        composite.ProgressTracker.GetSnapshot().RecentProviderAttempts!
            .Should().NotContain(p => p.Provider == "composite" && p.CurrentStatus == "no-data");
    }

    [Fact]
    public async Task GetDailyBarsAsync_AlreadyRateLimitedAndBudgetExhausted_PreservesRateLimitOutcome()
    {
        var provider = CreateMockProvider("p1", priority: 1);
        provider.GetDailyBarsAsync("SPY", null, null, Arg.Any<CancellationToken>())
            .ThrowsAsync(new RateLimitException("Throttled", provider: "p1", retryAfter: TimeSpan.FromMinutes(1)));
        using var composite = new CompositeHistoricalDataProvider([provider], maxRateLimitRetryBudget: TimeSpan.Zero);
        await Assert.ThrowsAsync<AggregateException>(() => composite.GetDailyBarsAsync("SPY", null, null));

        var failure = await Assert.ThrowsAsync<AggregateException>(() => composite.GetDailyBarsAsync("SPY", null, null));

        var rateLimit = failure.InnerExceptions.Should().ContainSingle().Which.Should().BeOfType<RateLimitException>().Subject;
        rateLimit.Provider.Should().Be("p1");
        rateLimit.RetryAfter.Should().BeGreaterThan(TimeSpan.Zero);
        _ = provider.Received(1).GetDailyBarsAsync("SPY", null, null, Arg.Any<CancellationToken>());
        var observations = composite.ProgressTracker.GetSnapshot().RecentProviderAttempts!;
        observations.Should().Contain(p => p.CurrentStatus == "skipped-rate-limited");
        observations.Should().NotContain(p => p.CurrentStatus == "waiting-for-rate-limit" || p.CurrentStatus == "no-data");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetDailyBarsAsync_AlreadyRateLimited_WaitsWithinBudgetAndRetries(bool includeBackedOffProvider)
    {
        var provider = CreateMockProvider("p1", priority: 1);
        provider.MaxRequestsPerWindow.Returns(1);
        provider.RateLimitWindow.Returns(TimeSpan.FromSeconds(1));
        provider.GetDailyBarsAsync("SPY", null, null, Arg.Any<CancellationToken>())
            .Returns(CreateBars("SPY", 1));
        var backedOff = CreateMockProvider("backoff", priority: 0);
        backedOff.GetDailyBarsAsync("SPY", null, null, Arg.Any<CancellationToken>())
            .ThrowsAsync(new DataProviderException("Connection failed", provider: "backoff"));
        IHistoricalDataProvider[] providers = includeBackedOffProvider
            ? [backedOff, provider]
            : [provider];
        using var composite = new CompositeHistoricalDataProvider(providers, maxRateLimitRetryBudget: TimeSpan.FromSeconds(3));
        await composite.GetDailyBarsAsync("SPY", null, null);

        var result = await composite.GetDailyBarsAsync("SPY", null, null);

        result.Should().ContainSingle();
        _ = provider.Received(2).GetDailyBarsAsync("SPY", null, null, Arg.Any<CancellationToken>());
        if (includeBackedOffProvider)
            _ = backedOff.Received(1).GetDailyBarsAsync("SPY", null, null, Arg.Any<CancellationToken>());
        composite.ProgressTracker.GetSnapshot().RecentProviderAttempts!
            .Should().Contain(p => p.CurrentStatus == "waiting-for-rate-limit");
    }

    [Fact]
    public async Task GetDailyBarsAsync_PersistentRateLimit_RetriesAtMostThreeTimes()
    {
        var provider = CreateMockProvider("p1", priority: 1);
        provider.GetDailyBarsAsync("SPY", null, null, Arg.Any<CancellationToken>())
            .ThrowsAsync(new RateLimitException("Throttled", provider: "p1", retryAfter: TimeSpan.FromMilliseconds(100)));
        using var composite = new CompositeHistoricalDataProvider([provider], maxRateLimitRetryBudget: TimeSpan.FromSeconds(10));

        await Assert.ThrowsAsync<AggregateException>(() => composite.GetDailyBarsAsync("SPY", null, null));

        provider.ReceivedCalls()
            .Count(call => call.GetMethodInfo().Name == nameof(IHistoricalDataProvider.GetDailyBarsAsync)
                && call.GetArguments() is ["SPY", null, null, CancellationToken])
            .Should().BeLessThanOrEqualTo(4);
        composite.ProgressTracker.GetSnapshot().RecentProviderAttempts!
            .Count(p => p.CurrentStatus == "waiting-for-rate-limit").Should().Be(3);
    }

    [Fact]
    public async Task GetDailyBarsAsync_CancelledWithAllProvidersInBackoff_PropagatesCancellation()
    {
        var provider = CreateMockProvider("p1", priority: 1);
        provider.GetDailyBarsAsync("SPY", null, null, Arg.Any<CancellationToken>())
            .ThrowsAsync(new DataProviderException("Connection failed", provider: "p1"));
        using var composite = CreateComposite(provider);
        await Assert.ThrowsAsync<AggregateException>(() => composite.GetDailyBarsAsync("SPY", null, null));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            composite.GetDailyBarsAsync("SPY", null, null, cancellation.Token));

        failure.CancellationToken.Should().Be(cancellation.Token);
        _ = provider.Received(1).GetDailyBarsAsync("SPY", null, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetDailyBarsAsync_CancelledWhileWaitingForRateLimit_StopsRetrying()
    {
        var provider = CreateMockProvider("p1", priority: 1);
        provider.GetDailyBarsAsync("SPY", null, null, Arg.Any<CancellationToken>())
            .ThrowsAsync(new RateLimitException("Throttled", provider: "p1", retryAfter: TimeSpan.FromSeconds(5)));
        using var composite = new CompositeHistoricalDataProvider([provider], maxRateLimitRetryBudget: TimeSpan.FromSeconds(10));
        using var cancellation = new CancellationTokenSource();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        composite.OnProgressUpdate += progress =>
        {
            if (progress.CurrentStatus == "waiting-for-rate-limit")
                waiting.TrySetResult();
        };

        var request = composite.GetDailyBarsAsync("SPY", null, null, cancellation.Token);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);

        failure.CancellationToken.Should().Be(cancellation.Token);
        _ = provider.Received(1).GetDailyBarsAsync("SPY", null, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetDailyBarsAsync_ProviderCancelsThenReturnsEmpty_PropagatesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        var provider = CreateMockProvider("p1", priority: 1);
        provider.GetDailyBarsAsync("SPY", null, null, cancellation.Token)
            .Returns(Array.Empty<HistoricalBar>()).AndDoes(_ => cancellation.Cancel());
        using var composite = CreateComposite(provider);

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            composite.GetDailyBarsAsync("SPY", null, null, cancellation.Token));

        failure.CancellationToken.Should().Be(cancellation.Token);
        composite.ProgressTracker.GetSnapshot().RecentProviderAttempts!
            .Should().NotContain(p => p.CurrentStatus == "no-data");
    }

    [Fact]
    public async Task GetAggregateBarsAsync_AllSupportingProvidersInBackoff_DoesNotReportNoData()
    {
        var provider = CreateMockProvider("p1", priority: 1, aggregate: true);
        var aggregate = ((IHistoricalAggregateBarProvider)provider);
        aggregate.SupportedGranularities.Returns([DataGranularity.Minute1]);
        aggregate.GetAggregateBarsAsync("SPY", DataGranularity.Minute1, null, null, Arg.Any<CancellationToken>())
            .ThrowsAsync(new DataProviderException("Connection failed", provider: "p1"));
        using var composite = CreateComposite(provider);
        await Assert.ThrowsAsync<AggregateException>(() =>
            composite.GetAggregateBarsAsync("SPY", DataGranularity.Minute1, null, null));

        var failure = await Assert.ThrowsAsync<AggregateException>(() =>
            composite.GetAggregateBarsAsync("SPY", DataGranularity.Minute1, null, null));

        failure.Message.Should().Contain("coverage was not checked");
        _ = aggregate.Received(1).GetAggregateBarsAsync("SPY", DataGranularity.Minute1, null, null, Arg.Any<CancellationToken>());
        composite.ProgressTracker.GetSnapshot().RecentProviderAttempts!
            .Should().NotContain(p => p.Provider == "composite" && p.CurrentStatus == "no-data");
    }

    [Fact]
    public async Task GetDailyBarsAsync_RespectsProviderPriorityOrder()
    {
        var callOrder = new List<string>();

        var p1 = CreateMockProvider("slow", priority: 10);
        p1.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<HistoricalBar>()).AndDoes(_ => callOrder.Add("slow"));

        var p2 = CreateMockProvider("fast", priority: 1);
        p2.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<HistoricalBar>()).AndDoes(_ => callOrder.Add("fast"));

        using var composite = CreateComposite(p1, p2);

        await composite.GetDailyBarsAsync("SPY", null, null);

        callOrder.Should().Equal("fast", "slow");
        // Providers should be tried in priority order (lower number first)
    }

    [Fact]
    public async Task IsAvailableAsync_ReturnsTrueIfAnyProviderAvailable()
    {
        var p1 = CreateMockProvider("p1", priority: 1);
        p1.IsAvailableAsync(Arg.Any<CancellationToken>())
            .Returns(false);

        var p2 = CreateMockProvider("p2", priority: 2);
        p2.IsAvailableAsync(Arg.Any<CancellationToken>())
            .Returns(true);

        using var composite = CreateComposite(p1, p2);

        var result = await composite.IsAvailableAsync();

        result.Should().BeTrue();
    }

    [Fact]
    public async Task IsAvailableAsync_ReturnsFalseIfAllUnavailable()
    {
        var p1 = CreateMockProvider("p1", priority: 1);
        p1.IsAvailableAsync(Arg.Any<CancellationToken>())
            .Returns(false);

        using var composite = CreateComposite(p1);

        var result = await composite.IsAvailableAsync();

        result.Should().BeFalse();
    }

    [Fact]
    public void ProviderHealth_InitializesForAllProviders()
    {
        var p1 = CreateMockProvider("alpha", priority: 1);
        var p2 = CreateMockProvider("beta", priority: 2);

        using var composite = CreateComposite(p1, p2);

        composite.ProviderHealth.Should().ContainKey("alpha");
        composite.ProviderHealth.Should().ContainKey("beta");
    }

    [Fact]
    public async Task GetDailyBarsAsync_AfterDispose_ThrowsObjectDisposedException()
    {
        var p1 = CreateMockProvider("p1", priority: 1);
        var composite = CreateComposite(p1);
        composite.Dispose();

        var act = () => composite.GetDailyBarsAsync("SPY", null, null);

        await act.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task GetDailyBarsAsync_RecordsRateLimitHit_OnRateLimitException()
    {
        var p1 = CreateMockProvider("p1", priority: 1);
        p1.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new RateLimitException("Rate limited", provider: "p1", retryAfter: TimeSpan.FromMinutes(1)));

        var bars = CreateBars("SPY", 2);
        var p2 = CreateMockProvider("p2", priority: 2);
        p2.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(bars);

        using var composite = CreateComposite(p1, p2);

        var result = await composite.GetDailyBarsAsync("SPY", null, null);

        result.Should().HaveCount(2, "should fail over to p2 after rate limit hit on p1");
    }

    [Fact]
    public async Task GetDailyBarsAsync_DoesNotTreatPlain429MessageAsRateLimit()
    {
        var p1 = CreateMockProvider("p1", priority: 1);
        p1.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("HTTP 429 Too Many Requests"));

        using var composite = CreateComposite(p1);

        var act = () => composite.GetDailyBarsAsync("SPY", null, null);

        await act.Should().ThrowAsync<AggregateException>()
            .WithMessage("*All providers failed*");

        composite.RateLimitStatus["p1"].IsRateLimited.Should().BeFalse(
            "the composite should only classify structured provider rate-limit failures");
        var events = composite.ProgressTracker.GetSnapshot().RecentProviderAttempts!;
        events.Should().Contain(e => e.Provider == "p1" && e.CurrentStatus == "failed");
        events.Should().NotContain(e => e.Provider == "p1" && e.CurrentStatus == "rate-limited");
    }

    [Fact]
    public async Task GetDailyBarsAsync_RecordsRateLimitHit_OnHttpRequestException429()
    {
        var p1 = CreateMockProvider("p1", priority: 1);
        p1.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("Too many requests", inner: null, HttpStatusCode.TooManyRequests));

        var bars = CreateBars("SPY", 2);
        var p2 = CreateMockProvider("p2", priority: 2);
        p2.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(bars);

        var history = new ProviderRateLimitHistory();
        using var composite = new CompositeHistoricalDataProvider([p1, p2], rateLimitHistory: history);

        var result = await composite.GetDailyBarsAsync("SPY", null, null);

        result.Should().HaveCount(2, "should fail over after a structured HTTP 429 rate-limit signal");
        composite.RateLimitStatus["p1"].IsRateLimited.Should().BeTrue();
        var events = composite.ProgressTracker.GetSnapshot().RecentProviderAttempts!;
        events.Should().Contain(e => e.Provider == "p1" && e.CurrentStatus == "rate-limited");
        history.Read("p1", 1).Should().ContainSingle(entry => entry.EventType == "rate-limited" && entry.HttpStatus == 429);
    }

    [Fact]
    public async Task HistoricalHttp429_RecordsDirectAndRoutedResponsesOnceEach_WithSeparateRotation()
    {
        using var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30)) }
        });
        using var direct = new ThrottledHttpProvider(new HttpClient(handler, disposeHandler: false));
        var error = await Assert.ThrowsAsync<RateLimitException>(() => direct.GetDailyBarsAsync("SPY", null, null));
        error.RetryAfter.Should().Be(TimeSpan.FromSeconds(30));
        var directEvent = ProviderRateLimitHistory.Shared.Read(direct.Name, 1).Should().ContainSingle().Subject;
        directEvent.EventType.Should().Be("rate-limited");
        directEvent.HttpStatus.Should().Be(429);
        directEvent.RequestsUsed.Should().Be(1);
        directEvent.ResetAt.Should().BeAfter(directEvent.Timestamp);

        // Use a fresh provider instance so the direct response's cooldown does not suppress the second send.
        using var routed = new ThrottledHttpProvider(new HttpClient(handler, disposeHandler: false));
        var fallback = CreateMockProvider("fallback", priority: 2);
        var bars = CreateBars("SPY", 2);
        fallback.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(bars);
        var meteredAdmissions = new List<string>();
        var unmeteredAdmissions = new List<string>();
        var sends = new List<string>();
        var throttles = new List<(string Provider, string Reason, TimeSpan? Wait)>();
        using var scope = new HistoricalBackfillRequestScope(
            provider =>
            {
                meteredAdmissions.Add(provider.Name);
                return 25;
            },
            (provider, _) =>
            {
                unmeteredAdmissions.Add(provider.Name);
                return Task.CompletedTask;
            },
            sends.Add,
            _ => { },
            (provider, reason, wait) => throttles.Add((provider, reason, wait)),
            retryRateLimited: false);
        using var composite = new CompositeHistoricalDataProvider([routed, fallback]);
        (await composite.GetDailyBarsAsync("SPY", null, null)).Should().BeEquivalentTo(bars);

        meteredAdmissions.Should().Equal(routed.Name);
        unmeteredAdmissions.Should().Equal("fallback");
        sends.Should().Equal(routed.Name);
        throttles.Should().Equal((routed.Name, "provider-rate-limit", (TimeSpan?)null));
        handler.CallCount.Should().Be(2);
        var history = ProviderRateLimitHistory.Shared.Read(direct.Name, 1);
        history.Where(entry => entry.EventType == "rate-limited").Should().HaveCount(2)
            .And.OnlyContain(entry => entry.HttpStatus == 429);
        var rotation = history.Should().ContainSingle(entry => entry.EventType == "rotated").Subject;
        rotation.NextProvider.Should().Be("fallback");
        rotation.HttpStatus.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RoutedHttp429_PersistsOneThrottleInTheSelectedDataRoot(bool compositeRoute)
    {
        var directory = Directory.CreateTempSubdirectory("meridian-routed-http-quota-");
        try
        {
            var writer = new AtomicFileWriterAdapter();
            var history = ProviderRateLimitHistory.ForDataRoot(directory.FullName, writer);
            using var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30)) }
            });
            using var provider = new ThrottledHttpProvider(new HttpClient(handler, disposeHandler: false));
            var unscopedEvents = ProviderRateLimitHistory.Shared.Read(provider.Name, 1).Count;
            if (compositeRoute)
            {
                var fallback = CreateMockProvider("fallback", priority: 2);
                fallback.GetDailyBarsAsync("SPY", null, null, Arg.Any<CancellationToken>())
                    .Returns(CreateBars("SPY", 2));
                using var composite = new CompositeHistoricalDataProvider([provider, fallback]);
                using var historyScope = history.BeginScope();
                (await composite.GetDailyBarsAsync("SPY", null, null)).Should().HaveCount(2);
            }
            else
            {
                using var admission = new BackfillRoutingAdmission([provider], 1, history);
                var error = await Assert.ThrowsAsync<RateLimitException>(() => admission.FetchPinnedAsync(
                    provider, "SPY", ct => provider.GetDailyBarsAsync("SPY", null, null, ct), null, CancellationToken.None));
                error.RetryAfter.Should().Be(TimeSpan.FromSeconds(30));
            }

            handler.CallCount.Should().Be(1);
            ProviderRateLimitHistory.Shared.Read(provider.Name, 1).Should().HaveCount(unscopedEvents);
            var rateLimit = history.Read(provider.Name, 1).Should().ContainSingle(entry => entry.EventType == "rate-limited").Which;
            rateLimit.HttpStatus.Should().Be(429);
            rateLimit.RequestsUsed.Should().Be(1);
            var reopenedHistory = new ProviderRateLimitHistory(directory.FullName, writer);
            reopenedHistory.TryReadDailyRollups(provider.Name, out var rollups).Should().BeTrue();
            var day = rollups.Should().ContainSingle().Which;
            day.ThrottleCount.Should().Be(1);
            day.RotationCount.Should().Be(compositeRoute ? 1 : 0);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task GetDailyBarsAsync_ThreeProviderCascade_P1DataException_P2RateLimit_P3Succeeds()
    {
        // Arrange – three providers with distinct failure modes, only the third returns data
        var bars = CreateBars("SPY", 7);

        var p1 = CreateMockProvider("p1", priority: 1);
        p1.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new DataProviderException("p1 connection failed", provider: "p1"));

        var p2 = CreateMockProvider("p2", priority: 2);
        p2.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new RateLimitException("p2 rate limited", provider: "p2", retryAfter: TimeSpan.FromMinutes(5)));

        var p3 = CreateMockProvider("p3", priority: 3);
        p3.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(bars);

        using var composite = CreateComposite(p1, p2, p3);

        // Act
        var result = await composite.GetDailyBarsAsync("SPY", null, null);

        // Assert
        result.Should().HaveCount(7, "composite must return p3 data after p1 and p2 fail");

        _ = p1.Received(1).GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>());
        _ = p2.Received(1).GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>());
        _ = p3.Received(1).GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void SupportedGranularities_AggregatesDistinctIntradayCapabilities()
    {
        var p1 = CreateMockProvider("p1", priority: 1, aggregate: true);
        var p1Aggregate = ((IHistoricalAggregateBarProvider)p1);
        p1Aggregate.SupportedGranularities.Returns([DataGranularity.Minute1, DataGranularity.Hour1]);

        var p2 = CreateMockProvider("p2", priority: 2, aggregate: true);
        var p2Aggregate = ((IHistoricalAggregateBarProvider)p2);
        p2Aggregate.SupportedGranularities.Returns([DataGranularity.Minute5, DataGranularity.Hour1]);

        using var composite = CreateComposite(p1, p2);

        composite.SupportedGranularities.Should().Contain(DataGranularity.Minute1);
        composite.SupportedGranularities.Should().Contain(DataGranularity.Minute5);
        composite.SupportedGranularities.Should().Contain(DataGranularity.Hour1);
        composite.SupportedGranularities.Should().HaveCount(3);
    }

    [Fact]
    public async Task GetAggregateBarsAsync_FailsOverToNextSupportingProvider()
    {
        var bars = CreateAggregateBars("SPY", 2, TimeSpan.FromMinutes(1), DomainAggregateTimeframe.Minute);

        var dailyOnly = CreateMockProvider("daily", priority: 1);

        var intradayFailing = CreateMockProvider("intraday1", priority: 2, aggregate: true);
        var intradayFailingAggregate = ((IHistoricalAggregateBarProvider)intradayFailing);
        intradayFailingAggregate.SupportedGranularities.Returns([DataGranularity.Minute1]);
        intradayFailingAggregate.GetAggregateBarsAsync("SPY", DataGranularity.Minute1, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new Exception("intraday1 failed"));

        var intradayWorking = CreateMockProvider("intraday2", priority: 3, aggregate: true);
        var intradayWorkingAggregate = ((IHistoricalAggregateBarProvider)intradayWorking);
        intradayWorkingAggregate.SupportedGranularities.Returns([DataGranularity.Minute1]);
        intradayWorkingAggregate.GetAggregateBarsAsync("SPY", DataGranularity.Minute1, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(bars);

        using var composite = CreateComposite(dailyOnly, intradayFailing, intradayWorking);

        var result = await composite.GetAggregateBarsAsync("SPY", DataGranularity.Minute1, null, null);

        result.Should().HaveCount(2);
        _ = intradayFailingAggregate.Received(1).GetAggregateBarsAsync("SPY", DataGranularity.Minute1, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>());
        _ = intradayWorkingAggregate.Received(1).GetAggregateBarsAsync("SPY", DataGranularity.Minute1, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetDailyBarsAsync_CrossValidation_ResolvesSymbolForValidationProvider()
    {
        var bars = CreateBars("SPY", 3);

        var p1 = CreateMockProvider("p1", priority: 1);
        p1.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(bars);

        var p2 = CreateMockProvider("p2", priority: 2);
        p2.GetDailyBarsAsync("spy.us", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(bars);

        var resolver = Substitute.For<Meridian.Infrastructure.Adapters.Core.SymbolResolution.ISymbolResolver>();
        resolver.MapSymbolAsync("SPY", "input", "p1", Arg.Any<CancellationToken>())
            .Returns("SPY");
        resolver.MapSymbolAsync("SPY", "input", "p2", Arg.Any<CancellationToken>())
            .Returns("spy.us");

        using var composite = new CompositeHistoricalDataProvider(
            new[] { p1, p2 },
            resolver,
            enableCrossValidation: true,
            enableRateLimitRotation: false);

        var result = await composite.GetDailyBarsAsync("SPY", null, null);

        result.Should().HaveCount(3);
        _ = p2.Received(1).GetDailyBarsAsync("spy.us", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>());
        _ = p2.DidNotReceive().GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetBars_RebindsMappedAliasesAndRetainsActualServingProvider()
    {
        var date = new DateOnly(2026, 7, 1);
        var start = new DateTimeOffset(2026, 7, 1, 14, 30, 0, TimeSpan.Zero);
        var provider = CreateMockProvider("serving", priority: 1, aggregate: true);
        provider.GetDailyBarsAsync("spy.us", date, date, Arg.Any<CancellationToken>())
            .Returns([new HistoricalBar("SPY.US", date, 100, 101, 99, 100, 1_000, "composite",
                PriceBasis: HistoricalPriceBasis.SplitAdjusted) { ExactVolume = 100.5m }]);
        var aggregate = ((IHistoricalAggregateBarProvider)provider);
        aggregate.SupportedGranularities.Returns([DataGranularity.Minute1]);
        aggregate.GetAggregateBarsAsync("spy.us", DataGranularity.Minute1, date, date, Arg.Any<CancellationToken>())
            .Returns([new AggregateBar("SPY.US", start, start.AddMinutes(1), 100, 101, 99, 100, 100, Source: "")
            { ExactVolume = 100.75m, AccumulatedVolume = 320, ExactAccumulatedVolume = 320.25m, IsPartial = true }]);
        var resolver = Substitute.For<Meridian.Infrastructure.Adapters.Core.SymbolResolution.ISymbolResolver>();
        resolver.MapSymbolAsync("SPY", "input", "serving", Arg.Any<CancellationToken>())
            .Returns("spy.us");
        using var composite = new CompositeHistoricalDataProvider([provider], resolver);

        var daily = await composite.GetDailyBarsAsync("SPY", date, date);
        var intraday = await composite.GetAggregateBarsAsync("SPY", DataGranularity.Minute1, date, date);

        daily.Should().ContainSingle(bar => bar.Symbol == "SPY" && bar.Source == "serving");
        daily.Single().PriceBasis.Should().Be(HistoricalPriceBasis.SplitAdjusted,
            "rebinding a provider alias must preserve the precise financial meaning of the returned prices");
        daily.Single().ExactVolume.Should().Be(100.5m);
        intraday.Should().ContainSingle(bar => bar.Symbol == "SPY" && bar.Source == "serving");
        var rebound = intraday.Single();
        rebound.ExactVolume.Should().Be(100.75m);
        rebound.AccumulatedVolume.Should().Be(320);
        rebound.ExactAccumulatedVolume.Should().Be(320.25m);
        rebound.IsPartial.Should().BeTrue();
    }

    [Fact]
    public async Task GetDailyBarsAsync_CanonicalResolutionCancellation_PropagatesWithoutCallingProvider()
    {
        var provider = CreateMockProvider("p1", priority: 1);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var resolver = Substitute.For<Meridian.Infrastructure.Adapters.Core.SymbolResolution.ISymbolResolver>();
        resolver.MapSymbolAsync("SPY", "input", "p1", cts.Token)
            .ThrowsAsync(new OperationCanceledException(cts.Token));

        using var composite = new CompositeHistoricalDataProvider(
            new[] { provider },
            resolver,
            enableRateLimitRotation: false);

        var act = () => composite.GetDailyBarsAsync("SPY", null, null, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        _ = provider.DidNotReceive().GetDailyBarsAsync(
                Arg.Any<string>(),
                Arg.Any<DateOnly?>(),
                Arg.Any<DateOnly?>(),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetDailyBarsAsync_CrossValidationCancellation_PropagatesToCaller()
    {
        var bars = CreateBars("SPY", 3);
        var primary = CreateMockProvider("p1", priority: 1);
        primary.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(bars);
        var validation = CreateMockProvider("p2", priority: 2);

        using var cts = new CancellationTokenSource();
        var resolver = Substitute.For<Meridian.Infrastructure.Adapters.Core.SymbolResolution.ISymbolResolver>();
        resolver.MapSymbolAsync("SPY", "input", "p1", cts.Token)
            .Returns("SPY");
        // The caller cancels during the validation lookup. (An OCE thrown while the caller's
        // token is still live is a provider-side failure, not caller cancellation.)
        resolver.MapSymbolAsync("SPY", "input", "p2", cts.Token)
            .ThrowsAsync(new OperationCanceledException(cts.Token)).AndDoes(_ => cts.Cancel());

        using var composite = new CompositeHistoricalDataProvider(
            new[] { primary, validation },
            resolver,
            enableCrossValidation: true,
            enableRateLimitRotation: false);

        var act = () => composite.GetDailyBarsAsync("SPY", null, null, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        _ = validation.DidNotReceive().GetDailyBarsAsync(
                Arg.Any<string>(),
                Arg.Any<DateOnly?>(),
                Arg.Any<DateOnly?>(),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetDailyBarsAsync_RaisesProgressEvents_AcrossFailover()
    {
        var bars = CreateBars("SPY", 3);

        var p1 = CreateMockProvider("p1", priority: 1);
        p1.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new Exception("p1 failed"));

        var p2 = CreateMockProvider("p2", priority: 2);
        p2.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(bars);

        using var composite = CreateComposite(p1, p2);
        var from = new DateOnly(2026, 7, 1);
        var to = new DateOnly(2026, 7, 2);

        await composite.GetDailyBarsAsync("SPY", from, to);

        var events = composite.ProgressTracker.GetSnapshot().RecentProviderAttempts!;
        events.Should().Contain(e => e.Provider == "p1" && e.CurrentStatus == "trying");
        events.Should().Contain(e => e.Provider == "p1" && e.CurrentStatus == "failed" && e.Error == "p1 failed");
        events.Should().Contain(e => e.Provider == "p2" && e.CurrentStatus == "trying");
        events.Should().Contain(e => e.Provider == "p2" && e.CurrentStatus == "completed" && e.BarsDownloaded == 3);
        events.Where(e => e.CurrentStatus == "trying").Select(e => e.ProviderAttempt).Should().Equal(1, 2);
        events.Should().OnlyContain(e => e.RangeStart == from && e.RangeEnd == to && e.Operation == "bars");
    }

    [Fact]
    public async Task GetDailyBarsAsync_RaisesExhaustedProgressEvent_WhenAllProvidersFail()
    {
        var p1 = CreateMockProvider("p1", priority: 1);
        p1.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new Exception("p1 failed"));

        using var composite = CreateComposite(p1);

        var act = () => composite.GetDailyBarsAsync("SPY", null, null);
        await act.Should().ThrowAsync<AggregateException>();

        var events = composite.ProgressTracker.GetSnapshot().RecentProviderAttempts!;
        events.Should().Contain(e =>
            e.Provider == "composite" &&
            e.CurrentStatus == "all-providers-failed" &&
            e.Error != null && e.Error.Contains("p1 failed"));
    }

    [Fact]
    public async Task GetDailyBarsAsync_SubscriberException_DoesNotBreakDataPath()
    {
        var bars = CreateBars("SPY", 4);

        var p1 = CreateMockProvider("p1", priority: 1);
        p1.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(bars);

        using var composite = CreateComposite(p1);
        var laterSubscriberRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        composite.OnProgressUpdate += _ => throw new InvalidOperationException("subscriber bug");
        composite.OnProgressUpdate += _ => laterSubscriberRan.TrySetResult();

        var result = await composite.GetDailyBarsAsync("SPY", null, null);
        await laterSubscriberRan.Task.WaitAsync(TimeSpan.FromSeconds(1));

        result.Should().HaveCount(4, "a faulty progress subscriber must never interrupt the data path");
    }

    #region Helpers

    private sealed class ThrottledHttpProvider(HttpClient client) : BaseHistoricalDataProvider(client, enableResilience: false)
    {
        public override string Name => "throttle-history-http-fixture";
        public override string DisplayName => Name;
        public override string Description => "Historical HTTP throttle fixture.";
        public override int Priority => 1;
        public override int MaxRequestsPerWindow => 4;
        protected override string HttpClientName => Name;

        public override async Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(
            string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
        {
            await ExecuteGetAndReadAsync("https://example.test/history", symbol, "daily bars", ct);
            return [];
        }
    }

    // aggregate: also implement IHistoricalAggregateBarProvider. Only the tests that opt in get it,
    // because the composite routes intraday requests by that interface.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetDailyBarsAsync_CrossValidation_RecordsTypedOutcomeOnReceiptOnlyWhenEnabled(bool enabled)
    {
        var bars = CreateBars("SPY", 3, HistoricalPriceBasis.Raw);
        var primary = CreateMockProvider("p1", priority: 1);
        primary.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(bars);
        var comparison = CreateMockProvider("p2", priority: 2);
        comparison.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(bars.Select(bar => new HistoricalBar(bar.Symbol, bar.SessionDate, bar.Open, bar.High, bar.Low,
                bar.Close * 1.005m, bar.Volume, "p2", bar.SequenceNumber, PriceBasis: bar.PriceBasis)).ToArray());
        using var composite = new CompositeHistoricalDataProvider(
            new[] { primary, comparison },
            enableCrossValidation: enabled,
            enableRateLimitRotation: false,
            crossValidationPolicy: () => new Meridian.Core.Config.CrossProviderTolerancePolicy(BackfillCloseTolerancePercent: 0.1));
        var capture = new BackfillProvenanceCapture(composite, DataGranularity.Daily, symbolTimelineResolution: false);

        await composite.GetDailyBarsAsync("SPY", null, null, capture, CancellationToken.None);
        var receipt = capture.Complete(
            BackfillProvenanceCapture.DescribeRequest(null, null, ["SPY"], DataGranularity.Daily, 1),
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

        receipt.ValidationProfile.CrossValidation.Should().Be(enabled);
        receipt.ValidationProfile.CrossValidationCloseTolerancePercent.Should().Be(enabled ? 0.1 : null,
            "a clone must be refused when the comparison tolerance has changed");
        receipt.ValidationProfile.CrossValidationBarsToCompare.Should().Be(enabled ? 5 : null);
        if (!enabled)
        {
            receipt.CrossValidationResults.Should().BeNull("receipts are unchanged unless validation ran");
            _ = comparison.DidNotReceive().GetDailyBarsAsync(
                Arg.Any<string>(), Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>());
            return;
        }

        var outcome = receipt.CrossValidationResults!.Value.Should().ContainSingle().Subject;
        outcome.Symbol.Should().Be("SPY");
        outcome.SourceProviderId.Should().Be(Meridian.Contracts.Operations.ProviderProvenanceLabels.ProviderId("p1"));
        outcome.ComparisonProviderId.Should().Be(Meridian.Contracts.Operations.ProviderProvenanceLabels.ProviderId("p2"));
        outcome.Status.Should().Be(Meridian.Contracts.Operations.ProviderCrossValidationStatus.Discrepant);
        outcome.BarsCompared.Should().Be(3);
        outcome.Discrepancies.Should().Be(3);
        outcome.Samples.Should().OnlyContain(sample => sample.DifferenceBps > 49m && sample.DifferenceBps < 50m);
    }

    [Fact]
    public void ProviderProvenanceReceipt_WithoutCrossValidationField_StillDeserializes()
    {
        var primary = CreateMockProvider("p1", priority: 1);
        using var composite = CreateComposite(primary);
        var capture = new BackfillProvenanceCapture(composite, DataGranularity.Daily, symbolTimelineResolution: false);
        capture.RecordCrossValidation(new Meridian.Contracts.Operations.ProviderCrossValidationResult(
            "SPY", "stooq", "tiingo", Meridian.Contracts.Operations.ProviderCrossValidationStatus.Discrepant, 1, 1, 0.1, 5,
            [new(new DateOnly(2026, 10, 1), 100m, 100.5m, 49.88m)]));
        var receipt = capture.Complete(
            BackfillProvenanceCapture.DescribeRequest(null, null, ["SPY"], DataGranularity.Daily, 1),
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);

        var json = System.Text.Json.JsonSerializer.Serialize(receipt, options);
        var roundTripped = System.Text.Json.JsonSerializer.Deserialize<Meridian.Contracts.Operations.ProviderProvenanceReceipt>(json, options)!;
        roundTripped.CrossValidationResults!.Value.Single().Samples.Single().DifferenceBps.Should().Be(49.88m);

        var legacy = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        legacy.Remove("crossValidationResults");
        System.Text.Json.JsonSerializer.Deserialize<Meridian.Contracts.Operations.ProviderProvenanceReceipt>(legacy.ToJsonString(), options)!
            .CrossValidationResults.Should().BeNull();
    }

    private IHistoricalDataProvider CreateMockProvider(string name, int priority, bool aggregate = false)
    {
        var mock = aggregate
            ? Substitute.For<IHistoricalDataProvider, IHistoricalAggregateBarProvider>()
            : Substitute.For<IHistoricalDataProvider>();
        mock.Name.Returns(name);
        mock.DisplayName.Returns(name);
        mock.Description.Returns($"Mock provider {name}");
        mock.Priority.Returns(priority);
        mock.RateLimitDelay.Returns(TimeSpan.Zero);
        mock.MaxRequestsPerWindow.Returns(int.MaxValue);
        mock.RateLimitWindow.Returns(TimeSpan.FromHours(1));
        mock.Capabilities.Returns(HistoricalDataCapabilities.None);
        mock.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        _mockProviders.Add(mock);
        return mock;
    }

    private static CompositeHistoricalDataProvider CreateComposite(params IHistoricalDataProvider[] mocks)
    {
        return new CompositeHistoricalDataProvider(
            mocks,
            enableRateLimitRotation: false);
    }

    private static IReadOnlyList<HistoricalBar> CreateBars(string symbol, int count, HistoricalPriceBasis basis = HistoricalPriceBasis.Unknown)
    {
        return Enumerable.Range(0, count)
            .Select(i => new HistoricalBar(
                symbol,
                DateOnly.FromDateTime(DateTime.Today.AddDays(-count + i)),
                100m + i, 105m + i, 95m + i, 102m + i,
                1000L * (i + 1),
                "test",
                i,
                PriceBasis: basis))
            .ToArray();
    }

    private static IReadOnlyList<AggregateBar> CreateAggregateBars(
        string symbol,
        int count,
        TimeSpan interval,
        DomainAggregateTimeframe timeframe)
    {
        var start = new DateTimeOffset(2024, 1, 2, 14, 30, 0, TimeSpan.Zero);
        return Enumerable.Range(0, count)
            .Select(i =>
            {
                var barStart = start + TimeSpan.FromTicks(interval.Ticks * i);
                return new AggregateBar(
                    Symbol: symbol,
                    StartTime: barStart,
                    EndTime: barStart + interval,
                    Open: 100m + i,
                    High: 101m + i,
                    Low: 99m + i,
                    Close: 100.5m + i,
                    Volume: 1000 + i,
                    Vwap: 100.25m + i,
                    TradeCount: 10 + i,
                    Timeframe: timeframe,
                    Source: "test",
                    SequenceNumber: i);
            })
            .ToArray();
    }

    #endregion
}
