using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Operations;
using Meridian.Core.Serialization;
using Meridian.Domain.Collectors;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Instruments.Options;
using Meridian.Storage.Replay;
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
    public async Task EqualClockOptionReads_RetainIndependentValuationsAndDeduplicateReplay()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var first = Quote(Contract(), delta: 0.54m);
            var next = Quote(first.Contract, delta: 0.55m);
            var rate = next with { Rho = -0.012m };
            MarketEvent QuoteEvent(OptionQuote q) => MarketEvent.OptionQuote(q.Timestamp, q.Symbol, q, q.Source);
            MarketEvent ChainEvent(OptionQuote q) => MarketEvent.OptionChain(Observed, "XYZ", Chain(q), q.Source);
            MarketEvent[] rows = [QuoteEvent(first), QuoteEvent(next), QuoteEvent(rate), ChainEvent(first), ChainEvent(next), ChainEvent(rate)];
            await using (var ledger = new PersistentDedupLedger(directory.FullName))
            {
                await ledger.InitializeAsync();
                foreach (var row in rows)
                    (await ledger.IsDuplicateAsync(row)).Should().BeFalse();
            }
            await using var recovered = new PersistentDedupLedger(directory.FullName);
            await recovered.InitializeAsync();
            foreach (var row in rows)
            {
                var payload = JsonSerializer.Serialize(row, MarketDataJsonContext.Default.MarketEvent);
                var replay = JsonSerializer.Deserialize(payload, MarketDataJsonContext.Default.MarketEvent)!;
                (await recovered.IsDuplicateAsync(replay)).Should().BeTrue();
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CausalReplay_OptionReadsWaitForTheLastIndependentComponent()
    {
        var early = Quote(Contract(), delta: 0.54m);
        var late = Quote(early.Contract, delta: 0.55m);
        var at = Observed.AddHours(1);
        var last = at.AddMinutes(1);
        late = late with
        {
            Observation = late.Observation! with
            {
                Underlying = late.Observation.Underlying with { ReceiptTimestamp = last }
            }
        };
        var chain = Chain(late);
        var directory = Directory.CreateTempSubdirectory();
        var file = Path.Combine(directory.FullName, "options.jsonl");
        try
        {
            // Older collectors did not stamp the envelope. The underlying
            // was received after both the quote and the chain metadata.
            MarketEvent[] records =
            [
                MarketEvent.OptionChain(Observed, "XYZ", chain, chain.Source),
                MarketEvent.OptionQuote(Observed, late.Symbol, late, late.Source) with { ReceivedAtUtc = at },
                MarketEvent.OptionQuote(Observed, early.Symbol, early, early.Source)
            ];
            await File.WriteAllLinesAsync(file, records.Select(row => JsonSerializer.Serialize(row, MarketDataJsonContext.HighPerformanceOptions)));
            async Task<List<MarketEvent>> Read(DateTimeOffset? cutoff)
            {
                var replay = new JsonlReplayer(file) { KnownBy = cutoff, OrderByReceipt = true };
                var rows = new List<MarketEvent>();
                await foreach (var evt in replay.ReadEventsAsync())
                    rows.Add(evt);
                return rows;
            }
            (await Read(at.AddTicks(-1))).Should().BeEmpty();
            var one = (await Read(at)).Should().ContainSingle().Which;
            one.Timestamp.Should().Be(at);
            var quote = one.Payload.Should().BeOfType<OptionQuote>().Subject;
            quote.Delta.Should().Be(0.54m);
            quote.Timestamp.Should().Be(Observed);
            var all = await Read(last);
            all.Select(item => item.Timestamp).Should().Equal(at, last, last);
            all.Select(item => item.ReceivedAtUtc).Should().Equal(at, last, last);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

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
        publisher.PublishedEvents.Should().OnlyContain(item => item.ReceivedAtUtc != default && item.ReceivedAtMonotonic > 0);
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
    public void Collector_CompleteEmptyInvalidationRequiresMatchingRetainedScope()
    {
        var collector = new OptionDataCollector(new TestMarketEventPublisher());
        var retained = Chain(Quote(Contract()));
        collector.OnChainSnapshot(retained, 2);

        collector.TryRemoveChain(retained).Should().BeFalse();
        collector.TryRemoveChain(retained, 10).Should().BeFalse();
        collector.GetLatestChain("XYZ", Expiry, 2).Should().BeSameAs(retained);
        collector.TryRemoveChain(retained, 2).Should().BeTrue();
        collector.GetLatestChain("XYZ", Expiry, 2).Should().BeNull();
    }

    [Fact]
    public void Collector_CompleteEmptyInvalidationCannotRemoveConcurrentReplacement()
    {
        var collector = new OptionDataCollector(new TestMarketEventPublisher());
        var earlier = Chain(Quote(Contract()));
        var replacement = earlier with { };
        collector.OnChainSnapshot(earlier, 2);
        collector.OnChainSnapshot(replacement, 2);

        collector.TryRemoveChain(earlier, 2).Should().BeFalse();
        collector.GetLatestChain("XYZ", Expiry, 2).Should().BeSameAs(replacement);
        collector.TryRemoveChain(replacement, 2).Should().BeTrue();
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
    public void Collector_UnchangedQuoteWithNewUnderlyingAndUnclockedGreeks_RetainsWholeIncomingObservation()
    {
        var publisher = new TestMarketEventPublisher();
        var collector = new OptionDataCollector(publisher);
        var current = Quote(Contract());
        var incoming = Quote(current.Contract, underlyingPrice: 102m, delta: 0.6m) with
        {
            Observation = current.Observation! with
            {
                Underlying = current.Observation.Underlying with { SourceTimestamp = Observed.AddMinutes(1) }
            }
        };

        collector.OnOptionQuote(current);
        collector.OnOptionQuote(incoming);

        collector.GetLatestQuote(current.Contract).Should().BeSameAs(incoming);
        collector.GetQuotesForUnderlying("XYZ").Should().ContainSingle().Which.Should().BeSameAs(incoming);
        incoming.Observation!.Quote.Should().BeSameAs(current.Observation!.Quote);
        incoming.Delta.Should().Be(0.6m);
        incoming.ImpliedVolatility.Should().BeNull();
        publisher.PublishedEvents.Select(item => item.Payload).Should().Equal(current, incoming);
    }

    [Fact]
    public void Collector_UnchangedQuoteWithNewOpenInterestDate_RetainsWholeIncomingObservation()
    {
        var collector = new OptionDataCollector(new TestMarketEventPublisher());
        var current = Quote(Contract(), openInterest: 100);
        var incoming = Quote(current.Contract, openInterest: 200) with
        {
            Observation = current.Observation! with { OpenInterestSourceDate = new DateOnly(2026, 12, 10) }
        };

        collector.OnOptionQuote(current);
        collector.OnOptionQuote(incoming);

        collector.GetLatestQuote(current.Contract).Should().BeSameAs(incoming);
    }

    [Fact]
    public void Collector_UnchangedQuoteWithNewTradeSourceTime_RetainsWholeIncomingObservation()
    {
        var collector = new OptionDataCollector(new TestMarketEventPublisher());
        var current = Quote(Contract(), lastPrice: 2.5m);
        current = current with
        {
            Observation = current.Observation! with { Trade = new(Observed.AddSeconds(-2), null, "REAL-TIME") { Feed = "opra" } }
        };
        var incoming = Quote(current.Contract, lastPrice: 2.6m) with
        {
            Observation = current.Observation! with
            {
                Trade = current.Observation.Trade! with { SourceTimestamp = Observed.AddMinutes(1) }
            }
        };

        collector.OnOptionQuote(current);
        collector.OnOptionQuote(incoming);

        collector.GetLatestQuote(current.Contract).Should().BeSameAs(incoming);
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("undated")]
    [InlineData("dated-without-price")]
    public void Collector_UnchangedQuoteWithNewlyEstablishedTradeEvidence_IsEnriched(string priorEvidence)
    {
        var collector = new OptionDataCollector(new TestMarketEventPublisher());
        var current = Quote(Contract());
        current = current with
        {
            Observation = current.Observation! with
            {
                Trade = priorEvidence == "absent" ? null
                    : new(priorEvidence == "undated" ? null : Observed.AddSeconds(-2), null, "REAL-TIME") { Feed = "opra" }
            }
        };
        var incoming = Quote(current.Contract, lastPrice: 2.6m) with
        {
            Observation = current.Observation! with
            {
                Trade = new(Observed.AddSeconds(-2), null, "REAL-TIME") { Feed = "opra" }
            }
        };

        collector.OnOptionQuote(current);
        collector.OnOptionQuote(incoming);

        collector.GetLatestQuote(current.Contract).Should().BeSameAs(incoming);
        incoming.Observation!.Quote.Should().BeSameAs(current.Observation!.Quote);
    }

    [Theory]
    [InlineData(false, 0L)]
    [InlineData(false, 200L)]
    [InlineData(true, 0L)]
    [InlineData(true, 200L)]
    public void Collector_UnchangedQuoteWithNewlyEstablishedOpenInterest_IsEnriched(bool dateAlreadyKnown, long observedCount)
    {
        var collector = new OptionDataCollector(new TestMarketEventPublisher());
        var current = Quote(Contract());
        current = current with
        {
            Observation = current.Observation! with
            {
                OpenInterestSourceDate = dateAlreadyKnown ? new DateOnly(2026, 12, 9) : null
            }
        };
        var incoming = Quote(current.Contract, openInterest: observedCount) with
        {
            Observation = current.Observation! with { OpenInterestSourceDate = new DateOnly(2026, 12, 9) }
        };

        collector.OnOptionQuote(current);
        collector.OnOptionQuote(incoming);

        collector.GetLatestQuote(current.Contract).Should().BeSameAs(incoming);
        incoming.OpenInterest.Should().Be(observedCount, "a source-observed zero is known evidence");
    }

    [Theory]
    [InlineData("bid-price")]
    [InlineData("ask-price")]
    [InlineData("bid-size")]
    [InlineData("ask-size")]
    public void Collector_EqualQuoteTimeWithConflictingBboCannotUseNewerUnderlyingAsAuthority(string field)
    {
        var collector = new OptionDataCollector(new TestMarketEventPublisher());
        var current = Quote(Contract());
        var incoming = Quote(current.Contract, bidPrice: field == "bid-price" ? 2.4m : 2.5m,
            askPrice: field == "ask-price" ? 2.7m : 2.6m,
            bidSize: field == "bid-size" ? 11 : 10, askSize: field == "ask-size" ? 13 : 12) with
        {
            Observation = current.Observation! with
            {
                Underlying = current.Observation.Underlying with { SourceTimestamp = Observed.AddMinutes(1) }
            }
        };

        collector.OnOptionQuote(current);
        collector.OnOptionQuote(incoming);

        collector.GetLatestQuote(current.Contract).Should().BeSameAs(current);
    }

    [Theory]
    [InlineData("underlying-time")]
    [InlineData("underlying-price")]
    [InlineData("underlying-feed")]
    [InlineData("underlying-time-missing")]
    [InlineData("trade-time")]
    [InlineData("trade-time-missing")]
    [InlineData("trade-component-missing")]
    [InlineData("trade-price-missing")]
    [InlineData("open-interest-date")]
    [InlineData("open-interest-date-missing")]
    [InlineData("open-interest-value")]
    [InlineData("open-interest-value-missing")]
    public void Collector_EqualQuoteTimeWithAdvancingComponentCannotHideRegressionOrConflict(string failure)
    {
        var collector = new OptionDataCollector(new TestMarketEventPublisher());
        var current = Quote(Contract(), lastPrice: 2.5m, openInterest: 100);
        current = current with
        {
            Observation = current.Observation! with { Trade = new(Observed.AddSeconds(-2), null, "REAL-TIME") { Feed = "opra" } }
        };
        var next = current.Observation! with
        {
            Trade = current.Observation.Trade! with { SourceTimestamp = Observed.AddMinutes(1) },
            OpenInterestSourceDate = new DateOnly(2026, 12, 10)
        };
        next = failure switch
        {
            "underlying-time" => next with { Underlying = next.Underlying with { SourceTimestamp = Observed.AddMinutes(-1) } },
            "underlying-feed" => next with { Underlying = next.Underlying with { Feed = "delayed_sip" } },
            "underlying-time-missing" => next with { Underlying = next.Underlying with { SourceTimestamp = null } },
            "trade-time" => next with { Trade = next.Trade! with { SourceTimestamp = Observed.AddMinutes(-1) } },
            "trade-time-missing" => next with { Trade = next.Trade! with { SourceTimestamp = null } },
            "trade-component-missing" => next with { Trade = null },
            "open-interest-date" => next with { OpenInterestSourceDate = new DateOnly(2026, 12, 8) },
            "open-interest-date-missing" => next with { OpenInterestSourceDate = null },
            "open-interest-value" => next with { OpenInterestSourceDate = current.Observation.OpenInterestSourceDate },
            _ => next
        };
        var incoming = Quote(current.Contract, underlyingPrice: failure == "underlying-price" ? 102m : 100m,
            lastPrice: failure == "trade-price-missing" ? null : 2.5m,
            openInterest: failure == "open-interest-value-missing" ? null : failure == "open-interest-value" ? 200 : 100)
            with
        { Observation = next };

        collector.OnOptionQuote(current);
        collector.OnOptionQuote(incoming);

        collector.GetLatestQuote(current.Contract).Should().BeSameAs(current);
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
        fallback.Capabilities.Returns(OptionsChainCapabilities.Basic with { DistinguishesEmptyFromUnavailable = true });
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
        provider.Capabilities.Returns(OptionsChainCapabilities.Basic with { DistinguishesEmptyFromUnavailable = true });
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

    private static OptionQuote Quote(OptionContractSpec contract, decimal underlyingPrice = 100m,
        decimal? lastPrice = null, long? openInterest = null, decimal? delta = null,
        decimal bidPrice = 2.5m, decimal askPrice = 2.6m, long bidSize = 10, long askSize = 12) => new(Observed,
        contract.OccSymbol ?? "XYZ270115C00100000", contract, bidPrice, bidSize, askPrice, askSize, underlyingPrice,
        LastPrice: lastPrice, Delta: delta, OpenInterest: openInterest, Source: "alpaca")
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
