using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Operations;
using Meridian.Domain.Collectors;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Instruments.Options;
using Meridian.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Meridian.Tests.Instruments.Options;

public sealed class OptionsObservationCollectionTests
{
    private static readonly DateOnly Expiry = new(2027, 1, 15);
    private static readonly DateTimeOffset Observed = new(2026, 12, 10, 15, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Collector_SeparatesSubCentStrikesWithoutRounding()
    {
        var collector = new OptionDataCollector(new TestMarketEventPublisher());
        var first = Quote(Contract(100.001m));
        var second = Quote(Contract(100.002m));

        collector.OnOptionQuote(first);
        collector.OnOptionQuote(second);

        collector.GetLatestQuote(first.Contract).Should().BeSameAs(first);
        collector.GetLatestQuote(second.Contract).Should().BeSameAs(second);
        collector.GetQuotesForUnderlying("XYZ").Should().HaveCount(2);
    }

    [Theory]
    [InlineData("XYZ1", 100, "American")]
    [InlineData("XYZ", 10, "American")]
    [InlineData("XYZ", 100, "European")]
    public void Collector_SeparatesNativeRootsMultipliersAndStyles(string root, ushort multiplier, string style)
    {
        var collector = new OptionDataCollector(new TestMarketEventPublisher());
        var standard = Quote(Contract(100m, "XYZ270115C00100000"));
        var distinct = Quote(Contract(100m, $"{root}270115C00100000", multiplier,
            Enum.Parse<OptionStyle>(style)));

        collector.OnOptionQuote(standard);
        collector.OnOptionQuote(distinct);

        collector.GetLatestQuote(standard.Contract).Should().BeSameAs(standard);
        collector.GetLatestQuote(distinct.Contract).Should().BeSameAs(distinct);
    }

    [Fact]
    public void Collector_RetainsSourceReceiptAndMissingOptionalValues()
    {
        var publisher = new TestMarketEventPublisher();
        var collector = new OptionDataCollector(publisher);
        var quote = Quote(Contract());
        var chain = Chain(quote);

        collector.OnOptionQuote(quote);
        collector.OnChainSnapshot(chain);

        collector.GetLatestQuote(quote.Contract).Should().BeSameAs(quote);
        collector.GetLatestChain("XYZ", Expiry).Should().BeSameAs(chain);
        quote.Timestamp.Should().Be(Observed);
        quote.Observation!.ReceiptTimestamp.Should().Be(Observed.AddHours(1));
        quote.Observation.OpenInterestSourceDate.Should().Be(new DateOnly(2026, 12, 9));
        quote.ImpliedVolatility.Should().BeNull();
        quote.Delta.Should().BeNull();
        quote.Volume.Should().BeNull();
        publisher.PublishedEvents.Select(item => item.Payload).Should().Equal(quote, chain);
    }

    [Fact]
    public void Collector_CannotReuseNarrowChainForDifferentRequestedCoverage()
    {
        var collector = new OptionDataCollector(new TestMarketEventPublisher());
        var chain = Chain(Quote(Contract()));

        collector.OnChainSnapshot(chain, strikeRange: 2);

        collector.GetLatestChain("XYZ", Expiry, 2).Should().BeSameAs(chain);
        collector.GetLatestChain("XYZ", Expiry, 10).Should().BeNull();
        collector.GetLatestChain("XYZ", Expiry).Should().BeNull();
        collector.GetLatestChain("XYZ", Expiry, 0).Should().BeNull();
    }

    [Fact]
    public void Collector_OlderSourceObservationCannotReplaceLatestButBothEventsArePublished()
    {
        var publisher = new TestMarketEventPublisher();
        var collector = new OptionDataCollector(publisher);
        var newest = Quote(Contract());
        var older = newest with
        {
            Observation = newest.Observation! with
            {
                ReceiptTimestamp = Observed.AddHours(2),
                Quote = newest.Observation.Quote with
                {
                    SourceTimestamp = Observed.AddSeconds(-1),
                    TimestampNanoseconds = newest.Observation.Quote.TimestampNanoseconds - 1_000_000_000
                }
            }
        };

        collector.OnOptionQuote(newest);
        collector.OnOptionQuote(older);

        collector.GetLatestQuote(newest.Contract).Should().BeSameAs(newest);
        publisher.PublishedEvents.Select(item => item.Payload).Should().Equal(newest, older);
    }

    [Fact]
    public void Collector_OrdersNativeNanosecondsWithinOneDotnetTickAndRetainsFirstEqualTime()
    {
        var collector = new OptionDataCollector(new TestMarketEventPublisher());
        var first = Quote(Contract());
        var later = first with
        {
            Observation = first.Observation! with
            {
                Quote = first.Observation.Quote with
                {
                    TimestampNanoseconds = first.Observation.Quote.TimestampNanoseconds + 1
                }
            }
        };
        var equalTime = later with { Observation = later.Observation! with { ReceiptTimestamp = Observed.AddHours(3) } };

        collector.OnOptionQuote(first);
        collector.OnOptionQuote(later);
        collector.OnOptionQuote(first);
        collector.OnOptionQuote(equalTime);

        collector.GetLatestQuote(first.Contract).Should().BeSameAs(later);
    }

    [Fact]
    public async Task Service_RetainsObservedFeedAndEntitlementWithoutIndicativeDefault()
    {
        var provider = Provider("alpaca");
        var chain = Chain(Quote(Contract()));
        provider.GetChainSnapshotAsync("XYZ", Expiry, 2, Arg.Any<CancellationToken>()).Returns(chain);
        var service = Service(new OptionDataCollector(new TestMarketEventPublisher()), provider);
        var provenance = service.BeginProvenance(null, 2);
        provenance.Sources.Single().FeedLabel.Should().Be("Options feed not yet observed");

        var result = await service.FetchChainSnapshotAsync("XYZ", Expiry, 2, provenance, CancellationToken.None);

        result!.Observation!.RequestedStrikeRange.Should().Be(2);
        result.Calls.Single().Should().BeSameAs(chain.Calls.Single());
        provenance.Sources.Single().FeedLabel.Should().Be("OPRA options; IEX underlying");
        provenance.Sources.Single().EntitlementLabel.Should().Be("Requested OPRA feed accepted; scope not reported");
        service.GetCachedChain("XYZ", Expiry, 2).Should().BeSameAs(result);
        service.GetCachedChain("XYZ", Expiry, 20).Should().BeNull();
    }

    [Theory]
    [InlineData(OptionsDataOutcome.Unavailable, OptionsChainAcquisitionOutcome.Unavailable)]
    [InlineData(OptionsDataOutcome.Incomplete, OptionsChainAcquisitionOutcome.Incomplete)]
    public async Task Service_FailedRefreshPreservesCachedObservationAndTypedOutcome(
        OptionsDataOutcome failure, OptionsChainAcquisitionOutcome expected)
    {
        var provider = Provider("alpaca");
        provider.GetChainSnapshotAsync("XYZ", Expiry, 2, Arg.Any<CancellationToken>())
            .ThrowsAsync(new OptionsDataUnavailableException(failure, "synthetic-failure", 1));
        var collector = new OptionDataCollector(new TestMarketEventPublisher());
        var oldChain = Chain(Quote(Contract()));
        collector.OnChainSnapshot(oldChain, 2);
        var service = Service(collector, provider);

        var result = await service.FetchChainSnapshotWithOutcomeAsync("XYZ", Expiry, 2);

        result.Outcome.Should().Be(expected);
        result.Chain.Should().BeNull();
        service.GetCachedChain("XYZ", Expiry, 2).Should().BeSameAs(oldChain);
    }

    [Fact]
    public async Task Service_EmptyFallbackCannotEraseIncompletePopulation()
    {
        var primary = Provider("alpaca", 1);
        primary.GetChainSnapshotAsync("XYZ", Expiry, null, Arg.Any<CancellationToken>())
            .ThrowsAsync(new OptionsDataUnavailableException(OptionsDataOutcome.Incomplete, "missing-page", 1));
        var fallback = Provider("polygon", 2);
        fallback.GetChainSnapshotAsync("XYZ", Expiry, null, Arg.Any<CancellationToken>())
            .Returns((OptionChainSnapshot?)null);
        var service = Service(new OptionDataCollector(new TestMarketEventPublisher()), primary, fallback);

        var result = await service.FetchChainSnapshotWithOutcomeAsync("XYZ", Expiry);

        result.Outcome.Should().Be(OptionsChainAcquisitionOutcome.Incomplete);
        result.Chain.Should().BeNull();
    }

    [Fact]
    public async Task Service_SuccessfulFallbackReplacesFailedAttempt()
    {
        var primary = Provider("alpaca", 1);
        primary.GetChainSnapshotAsync("XYZ", Expiry, null, Arg.Any<CancellationToken>())
            .ThrowsAsync(new OptionsDataUnavailableException(OptionsDataOutcome.Incomplete, "missing-page", 1));
        var fallback = Provider("polygon", 2);
        var chain = Chain(Quote(Contract()));
        fallback.GetChainSnapshotAsync("XYZ", Expiry, null, Arg.Any<CancellationToken>()).Returns(chain);
        var service = Service(new OptionDataCollector(new TestMarketEventPublisher()), primary, fallback);

        var result = await service.FetchChainSnapshotWithOutcomeAsync("XYZ", Expiry);

        result.Outcome.Should().Be(OptionsChainAcquisitionOutcome.Complete);
        result.Chain.Should().BeSameAs(chain);
    }

    [Fact]
    public async Task Service_EmptyAndNoProviderRemainDifferentOutcomes()
    {
        var provider = Provider("alpaca");
        provider.GetChainSnapshotAsync("XYZ", Expiry, null, Arg.Any<CancellationToken>())
            .Returns((OptionChainSnapshot?)null);
        var collector = new OptionDataCollector(new TestMarketEventPublisher());

        (await Service(collector, provider).FetchChainSnapshotWithOutcomeAsync("XYZ", Expiry))
            .Outcome.Should().Be(OptionsChainAcquisitionOutcome.Empty);
        (await Service(collector).FetchChainSnapshotWithOutcomeAsync("XYZ", Expiry))
            .Outcome.Should().Be(OptionsChainAcquisitionOutcome.Unavailable);
    }

    [Fact]
    public async Task Service_CancellationPropagatesEvenWithoutProviders()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var service = Service(new OptionDataCollector(new TestMarketEventPublisher()));

        var action = () => service.FetchChainSnapshotWithOutcomeAsync("XYZ", Expiry, ct: cancellation.Token);

        await action.Should().ThrowAsync<OperationCanceledException>();
    }

    private static OptionsChainService Service(OptionDataCollector collector, params IOptionsChainProvider[] providers)
        => new(collector, NullLogger<OptionsChainService>.Instance, providers);

    private static IOptionsChainProvider Provider(string id, int priority = 1)
    {
        var provider = Substitute.For<IOptionsChainProvider>();
        provider.ProviderId.Returns(id);
        provider.ProviderPriority.Returns(priority);
        return provider;
    }

    private static OptionContractSpec Contract(decimal strike = 100m, string? native = null,
        ushort multiplier = 100, OptionStyle style = OptionStyle.American)
        => new("XYZ", strike, Expiry, OptionRight.Call, style, multiplier, "ALPACA", "USD", native);

    private static OptionQuote Quote(OptionContractSpec contract) => new(Observed,
        contract.OccSymbol ?? "XYZ270115C00100000", contract, 2.5m, 10, 2.6m, 12, 100m, Source: "alpaca")
    {
        Observation = new(Observed.AddHours(1), Provenance,
            new(Observed, (Observed.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100 + 17, "REAL-TIME") { Feed = "opra" },
            new(Observed.AddSeconds(-1), null, "REAL-TIME") { Feed = "iex" })
        {
            OpenInterestSourceDate = new(2026, 12, 9),
            ContractReceiptTimestamp = Observed.AddMinutes(59)
        }
    };

    private static OptionChainSnapshot Chain(OptionQuote quote) => new(Observed, "XYZ", 100m,
        Expiry, [quote.Contract.Strike], [quote], [], Source: "alpaca")
    {
        Observation = new(Observed.AddHours(1), Provenance, 1, 1) { Underlying = quote.Observation!.Underlying }
    };

    private static ProviderProvenanceSource Provenance => new("alpaca", null, "Paper",
        "OPRA options; IEX underlying", "Requested OPRA feed accepted; scope not reported", "Independent source observations");
}
