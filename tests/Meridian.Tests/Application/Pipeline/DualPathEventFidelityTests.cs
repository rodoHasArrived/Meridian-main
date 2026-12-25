using System.Diagnostics;
using FluentAssertions;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Performance;
using Meridian.Domain.Events;
using Meridian.Storage.Interfaces;
using Xunit;

namespace Meridian.Tests.Pipeline;

/// <summary>
/// An event that crosses the hot-path ring must reach storage equal to what was published: the
/// ring used to carry only a price/size struct, so timestamps, venue, conditions and trace were lost.
/// </summary>
public sealed class DualPathEventFidelityTests
{
    private static readonly DateTimeOffset EventTime =
        new(2026, 3, 2, 9, 30, 0, 125, TimeSpan.FromHours(-5));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TryPublish_FullyPopulatedTrade_ReachesStorageUnchanged(bool startConsumers)
    {
        var published = FullTrade(7);
        var stored = (await RoundTripAsync(startConsumers, pipeline =>
        {
            pipeline.TryPublish(in published).Should().BeTrue();
            pipeline.HotTradePublished.Should().Be(1, "this covers the ring, not the fallback");
        })).Should().ContainSingle().Subject;

        stored.Should().Be(published);
        // DateTimeOffset equality compares instants only, so the offsets need their own check.
        stored.Timestamp.Offset.Should().Be(TimeSpan.FromHours(-5));
        stored.ExchangeTimestamp!.Value.Offset.Should().Be(TimeSpan.FromHours(-5));
        var trade = stored.Payload.Should().BeOfType<Trade>().Subject;
        trade.Timestamp.Offset.Should().Be(TimeSpan.FromHours(-5));
        trade.RawConditions.Should().Equal("@", "I");
        trade.CanonicalConditions.Should().Equal(CanonicalTradeCondition.Regular);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TryPublish_FullyPopulatedQuote_ReachesStorageUnchanged(bool startConsumers)
    {
        var published = FullQuote(7);
        var stored = (await RoundTripAsync(startConsumers, pipeline =>
        {
            pipeline.TryPublish(in published).Should().BeTrue();
            pipeline.HotQuotePublished.Should().Be(1, "this covers the ring, not the fallback");
        })).Should().ContainSingle().Subject;

        stored.Should().Be(published);
        stored.Timestamp.Offset.Should().Be(TimeSpan.FromHours(-5));
        var quote = stored.Payload.Should().BeOfType<BboQuotePayload>().Subject;
        quote.Timestamp.Offset.Should().Be(TimeSpan.FromHours(-5));
        quote.IsProviderSequence.Should().BeTrue();
    }

    [Fact]
    public async Task IdenticalTradesToldApartByArrivalOnly_AllReachStorageInOrder()
    {
        var published = Enumerable.Range(1, 3).Select(arrival =>
        {
            var evt = PlainTrade(0);
            return evt with { Payload = ((Trade)evt.Payload!) with { ArrivalId = $"session-{arrival}" } };
        }).ToArray();

        var stored = await RoundTripAsync(startConsumers: true, pipeline =>
        {
            foreach (var evt in published)
                pipeline.TryPublish(in evt).Should().BeTrue();
        });

        stored.Select(evt => ((Trade)evt.Payload!).ArrivalId).Should().Equal("session-1", "session-2", "session-3");
    }

    [Fact]
    public async Task SameSymbol_EvidenceRichPlainAndRawTrades_KeepPublicationOrder()
    {
        const int count = 300;
        var symbols = new SymbolTable();
        var symbolId = symbols.GetOrAdd("SPY");
        var stored = await RoundTripAsync(startConsumers: true, pipeline =>
        {
            for (var sequence = 1; sequence <= count; sequence++)
            {
                var accepted = (sequence % 3) switch
                {
                    0 => pipeline.TryPublish(FullTrade(sequence)),
                    1 => pipeline.TryPublish(PlainTrade(sequence)),
                    _ => pipeline.TryPublishTrade(new RawTradeEvent(
                        EventTime.UtcTicks, symbolId, 100m, 1, (byte)AggressorSide.Buy, sequence))
                };
                accepted.Should().BeTrue();
            }

            pipeline.HotTradeFallbacks.Should().Be(0);
        }, symbols);

        stored.Select(evt => evt.Sequence).Should().Equal(Enumerable.Range(1, count).Select(i => (long)i));
    }

    [Fact]
    public async Task TryPublish_UnderAnActivity_StampsThePublishersTrace_NotTheConsumersOrTheStoppingCallers()
    {
        var events = new[] { PlainTrade(1), PlainTrade(2) };
        ActivityContext publisher = default;
        List<MarketEvent> stored;

        using (var host = new Activity("host.startup").SetIdFormat(ActivityIdFormat.W3C).Start())
        {
            stored = await RoundTripAsync(startConsumers: false, pipeline =>
            {
                using (var receive = new Activity("provider.receive").SetIdFormat(ActivityIdFormat.W3C).Start())
                {
                    publisher = receive.Context;
                    pipeline.TryPublish(in events[0]).Should().BeTrue();
                }

                Activity.Current = null;
                pipeline.TryPublish(in events[1]).Should().BeTrue();
                Activity.Current = host;
            });
        }

        stored.Should().HaveCount(2);
        stored[0].TraceId.Should().Be(publisher.TraceId.ToString());
        stored[0].ParentSpanId.Should().Be(publisher.SpanId.ToString());
        stored[1].TraceId.Should().BeNull("it was published outside any trace");
    }

    private static async Task<List<MarketEvent>> RoundTripAsync(
        bool startConsumers,
        Action<DualPathEventPipeline> publish,
        SymbolTable? symbols = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var sink = new RecordingSink();
        await using var slowPath = new EventPipeline(sink, capacity: 4_096, enablePeriodicFlush: false);
        await using var pipeline = new DualPathEventPipeline(
            slowPath, symbols ?? new SymbolTable(), ringBufferCapacity: 1_024, startConsumers: startConsumers);

        publish(pipeline);

        (await pipeline.StopAsync(timeout.Token)).Succeeded.Should().BeTrue();
        await slowPath.FlushAsync(timeout.Token);
        return sink.Events;
    }

    private static MarketEvent PlainTrade(long sequence)
        => MarketEvent.Trade(
            EventTime,
            "SPY",
            new Trade(EventTime, "SPY", 100m, 1, AggressorSide.Buy, sequence),
            "TEST",
            sequence);

    private static MarketEvent FullTrade(long sequence)
        => PlainTrade(sequence) with
        {
            Payload = new Trade(
                EventTime.AddTicks(-3), "SPY", 100.25m, 10, AggressorSide.Sell, sequence + 1_000,
                StreamId: "trade-1", Venue: "XNAS", RawConditions: ["@", "I"])
            {
                CanonicalConditions = [CanonicalTradeCondition.Regular]
            },
            ExchangeTimestamp = EventTime.AddMilliseconds(-2),
            ReceivedAtUtc = new DateTimeOffset(2026, 3, 2, 14, 30, 0, 130, TimeSpan.Zero),
            ReceivedAtMonotonic = 123_456_789,
            BackfillRevisionId = "rev-1"
        };

    private static MarketEvent FullQuote(long sequence)
        => new(
            EventTime,
            "SPY",
            MarketEventType.BboQuote,
            new BboQuotePayload(
                EventTime.AddTicks(-3), "SPY", 100m, 5, 100.02m, 6, 100.01m, 0.02m, sequence + 1_000,
                StreamId: "quotes-1", Venue: "XNAS", IsProviderSequence: true),
            sequence,
            "TEST",
            ExchangeTimestamp: EventTime.AddMilliseconds(-2),
            ReceivedAtUtc: new DateTimeOffset(2026, 3, 2, 14, 30, 0, 130, TimeSpan.Zero),
            ReceivedAtMonotonic: 123_456_789,
            CanonicalSymbol: "SPY.US",
            CanonicalizationVersion: 2,
            CanonicalVenue: "XNAS",
            SecurityId: Guid.NewGuid(),
            TraceId: "0af7651916cd43dd8448eb211c80319c",
            ParentSpanId: "b7ad6b7169203331");

    private sealed class RecordingSink : IStorageSink
    {
        public List<MarketEvent> Events { get; } = [];

        public ValueTask AppendAsync(MarketEvent evt, CancellationToken ct = default)
        {
            Events.Add(evt);
            return ValueTask.CompletedTask;
        }

        public Task FlushAsync(CancellationToken ct = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
