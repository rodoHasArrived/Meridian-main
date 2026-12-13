using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Collectors;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Instruments.Options;
using Meridian.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Instruments.Options;

public sealed class OptionsEmptyObservationCollectionTests
{
    private static readonly DateOnly Expiry = new(2027, 1, 15);
    private static readonly DateTimeOffset Observed = new(2026, 12, 10, 15, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ConfirmedEmpty_RemovesOnlyPriorMatchingRangeWithoutPublishingAnInventedChain()
    {
        var publisher = new TestMarketEventPublisher();
        var collector = new OptionDataCollector(publisher);
        collector.OnChainSnapshot(Chain(), strikeRange: 10);
        var provider = EmptyProvider();
        var service = Service(collector, provider);

        var result = await service.FetchChainSnapshotWithOutcomeAsync("XYZ", Expiry, 10);

        result.Outcome.Should().Be(OptionsChainAcquisitionOutcome.Empty);
        result.Chain.Should().BeNull();
        service.GetCachedChain("XYZ", Expiry, 10).Should().BeNull();
        collector.GetChainsForUnderlying("XYZ").Should().BeEmpty();
        publisher.PublishedEvents.Should().ContainSingle("empty acquisition is not a fabricated market snapshot");
    }

    [Fact]
    public async Task ConfirmedEmpty_ForDifferentRequestedRange_PreservesExistingCoverage()
    {
        var collector = new OptionDataCollector(new TestMarketEventPublisher());
        var retained = Chain();
        collector.OnChainSnapshot(retained, strikeRange: 2);
        var service = Service(collector, EmptyProvider());

        var result = await service.FetchChainSnapshotWithOutcomeAsync("XYZ", Expiry, 10);

        result.Outcome.Should().Be(OptionsChainAcquisitionOutcome.Empty);
        service.GetCachedChain("XYZ", Expiry, 2).Should().BeSameAs(retained);
    }

    [Fact]
    public async Task ConfirmedEmpty_AfterConcurrentSuccessfulRefresh_DoesNotEraseReplacement()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var collector = new OptionDataCollector(new TestMarketEventPublisher());
        collector.OnChainSnapshot(Chain(), strikeRange: 10);
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<OptionChainSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = EmptyProvider();
        provider.GetChainSnapshotAsync("XYZ", Expiry, 10, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            started.TrySetResult(true);
            return response.Task;
        });
        var service = Service(collector, provider);

        var emptyRead = service.FetchChainSnapshotWithOutcomeAsync("XYZ", Expiry, 10, timeout.Token);
        await started.Task.WaitAsync(timeout.Token);
        var replacement = Chain(Observed.AddMinutes(1));
        collector.OnChainSnapshot(replacement, strikeRange: 10);
        response.SetResult(null);
        var result = await emptyRead.WaitAsync(timeout.Token);

        result.Outcome.Should().Be(OptionsChainAcquisitionOutcome.Empty);
        service.GetCachedChain("XYZ", Expiry, 10).Should().BeSameAs(replacement);
    }

    [Fact]
    public async Task CancellationAfterEmptyProviderResponse_DoesNotInvalidateRetainedChain()
    {
        using var cancellation = new CancellationTokenSource();
        var collector = new OptionDataCollector(new TestMarketEventPublisher());
        var retained = Chain();
        collector.OnChainSnapshot(retained, strikeRange: 10);
        var provider = EmptyProvider();
        provider.GetChainSnapshotAsync("XYZ", Expiry, 10, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            cancellation.Cancel();
            return Task.FromResult<OptionChainSnapshot?>(null);
        });
        var service = Service(collector, provider);

        Func<Task> read = () => service.FetchChainSnapshotWithOutcomeAsync("XYZ", Expiry, 10, cancellation.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
        service.GetCachedChain("XYZ", Expiry, 10).Should().BeSameAs(retained);
    }

    [Theory]
    [InlineData("legacy-only")]
    [InlineData("legacy-before-empty")]
    [InlineData("empty-before-legacy")]
    public async Task LegacyNullResult_CannotBecomeConfirmedEmptyOrEraseRetainedChain(string routing)
    {
        var collector = new OptionDataCollector(new TestMarketEventPublisher());
        var retained = Chain();
        collector.OnChainSnapshot(retained, strikeRange: 10);
        var legacy = EmptyProvider(false, "legacy", routing == "empty-before-legacy" ? 2 : 1);
        var verified = EmptyProvider(true, "verified", routing == "empty-before-legacy" ? 1 : 2);
        IOptionsChainProvider[] providers = routing == "legacy-only" ? [legacy] : [legacy, verified];
        var service = new OptionsChainService(collector, NullLogger<OptionsChainService>.Instance, providers);

        var result = await service.FetchChainSnapshotWithOutcomeAsync("XYZ", Expiry, 10);

        result.Outcome.Should().Be(OptionsChainAcquisitionOutcome.Unavailable);
        service.GetCachedChain("XYZ", Expiry, 10).Should().BeSameAs(retained);
        await legacy.Received(1).GetChainSnapshotAsync("XYZ", Expiry, 10, Arg.Any<CancellationToken>());
        if (routing != "legacy-only")
            await verified.Received(1).GetChainSnapshotAsync("XYZ", Expiry, 10, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LegacyEmptyListings_RemainUnavailableWithoutDeclaringAbsence()
    {
        var provider = EmptyProvider(reportsCompleteEmpty: false);
        provider.GetExpirationsAsync("XYZ", Arg.Any<CancellationToken>()).Returns(Array.Empty<DateOnly>());
        provider.GetStrikesAsync("XYZ", Expiry, Arg.Any<CancellationToken>()).Returns(Array.Empty<decimal>());
        var service = Service(new OptionDataCollector(new TestMarketEventPublisher()), provider);

        var expirations = await service.GetExpirationsWithOutcomeAsync("XYZ");
        var strikes = await service.GetStrikesWithOutcomeAsync("XYZ", Expiry);

        expirations.Outcome.Should().Be(OptionsChainAcquisitionOutcome.Unavailable);
        strikes.Outcome.Should().Be(OptionsChainAcquisitionOutcome.Unavailable);
    }

    private static IOptionsChainProvider EmptyProvider(bool reportsCompleteEmpty = true,
        string id = "alpaca", int priority = 1)
    {
        var provider = Substitute.For<IOptionsChainProvider>();
        provider.ProviderId.Returns(id);
        provider.ProviderPriority.Returns(priority);
        provider.Capabilities.Returns(OptionsChainCapabilities.Basic with
        {
            DistinguishesEmptyFromUnavailable = reportsCompleteEmpty
        });
        provider.GetChainSnapshotAsync("XYZ", Expiry, Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<OptionChainSnapshot?>(null));
        return provider;
    }

    private static OptionsChainService Service(OptionDataCollector collector, IOptionsChainProvider provider)
        => new(collector, NullLogger<OptionsChainService>.Instance, provider);

    private static OptionChainSnapshot Chain(DateTimeOffset? timestamp = null)
    {
        var observationTime = timestamp ?? Observed;
        var contract = new OptionContractSpec("XYZ", 100m, Expiry, OptionRight.Call);
        var quote = new OptionQuote(observationTime, "XYZ270115C00100000", contract,
            2.5m, 10, 2.6m, 12, 100m, Source: "alpaca");
        return new(observationTime, "XYZ", 100m, Expiry, [100m], [quote], [], Source: "alpaca");
    }
}
