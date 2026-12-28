using FluentAssertions;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Replay;
using Xunit;

namespace Meridian.Tests.Providers;

public sealed partial class StreamingObservationIntegrityTests
{
    [Fact]
    public async Task OvernightUpgrade_AllRawReceiptsSurviveButTheEffectiveTradeCanOnlyBeCancelledOnce()
    {
        var monday = new DateOnly(2026, 12, 7);
        var sunday = monday.AddDays(-1);
        var executed = new DateTimeOffset(2026, 12, 7, 2, 30, 0, TimeSpan.Zero);
        var cancelled = executed.AddHours(3);
        const string source = MarketDataSources.Alpaca;
        var legacy = new Trade(executed, "PREF", 25, 1000, AggressorSide.Unknown, 123, "ALPACA", "N")
        {
            Origin = new("sip", sunday, "123", "A")
        };
        var revised = legacy with { Origin = legacy.Origin with { TradingDate = monday } };
        var legacyIdentity = legacy.NativeIdentity();
        var rows = new[]
        {
            MarketEvent.Trade(executed, "PREF", legacy, source) with { ReceivedAtUtc = executed.AddSeconds(1) },
            MarketEvent.Trade(executed, "PREF", revised, source) with { ReceivedAtUtc = executed.AddSeconds(2) },
            new MarketEvent(cancelled, "PREF", MarketEventType.TradeAmendment,
                new TradeAmendment(cancelled, "PREF", "sip", monday, "N", "A", "123", 25, 1000, null, "C"),
                Source: source, ReceivedAtUtc: cancelled.AddSeconds(1))
        };
        await WriteAsync(new StorageOptions { RootPath = _root }, rows);
        var raw = await ReadAsync(new JsonlReplayer(_root));
        raw.Should().HaveCount(3);
        raw.Select(e => e.Payload).OfType<Trade>().Single(t => t.Origin!.TradingDate == sunday)
            .NativeIdentity().Should().Be(legacyIdentity);
        var before = await ReadAsync(new JsonlReplayer(_root)
        { EffectiveObservations = true, KnownBy = executed.AddMinutes(1) });
        before.Should().ContainSingle().Which.Payload.As<Trade>().Origin!.TradingDate.Should().Be(monday);
        (await ReadAsync(new JsonlReplayer(_root) { EffectiveObservations = true })).Should().BeEmpty();

        var marks = new TradeMarkProjection();
        marks.Apply(rows[0]).Should().BeTrue();
        marks.Current!.Origin!.TradingDate.Should().Be(monday);
        marks.Apply(rows[2]).Should().BeTrue();
        marks.Current.Should().BeNull();
        legacy.Origin.TradingDate.Should().Be(sunday);
        new TradeLifecycle().Resolve(MarketDataSources.Polygon, legacy).Effective.Should().BeSameAs(legacy);
        var otherStream = legacy with { Origin = legacy.Origin with { Feed = "us" } };
        new TradeLifecycle().Resolve(source, otherStream).Effective.Should().BeSameAs(otherStream);
    }

    [Fact]
    public void OvernightUpgrade_CorrectedAndLegacyCopiesShareOneEdgeAndCiteTheRetainedDigest()
    {
        const string source = MarketDataSources.Alpaca;
        var monday = new DateOnly(2026, 12, 7);
        var executed = new DateTimeOffset(2026, 12, 7, 2, 30, 0, TimeSpan.Zero);
        var print = new Trade(executed, "PREF", 25, 1000, AggressorSide.Unknown, 123, "ALPACA", "N")
        {
            Origin = new("sip", monday, "123", "A")
        };
        var correction = new TradeAmendment(executed.AddSeconds(4), "PREF", "sip", monday.AddDays(-1),
            "N", "A", "123", 25, 1000, null, "correction", "127", 24.75m, 800);
        var digest = correction.Identity();
        var index = new TradeLifecycle();
        index.Add(source, correction, executed.AddSeconds(5)).Should().BeTrue();
        index.Add(source, correction with { TradingDate = monday }, executed.AddSeconds(6)).Should().BeFalse();
        var result = index.Resolve(source, correction, [print]);
        result.Status.Should().Be(TradeDisposition.Corrected);
        result.LastAmendmentId.Should().Be(digest);
        result.Effective!.Quantity.Should().Be(800);
        result.Effective.Origin!.TradingDate.Should().Be(monday);
        index.Add(source, new(executed.AddHours(3), "PREF", "sip", monday,
            "N", "A", "127", 24.75m, 800, null, "C")).Should().BeTrue();
        index.Resolve(source, print).Status.Should().Be(TradeDisposition.Cancelled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OvernightUpgrade_DuplicateReceiptsAlwaysCiteTheEarliestEvidence(bool simultaneous)
    {
        const string source = MarketDataSources.Alpaca;
        var at = new DateTimeOffset(2026, 12, 7, 2, 30, 0, TimeSpan.Zero);
        var monday = new DateOnly(2026, 12, 7);
        var print = new Trade(at, "PREF", 25, 1000, AggressorSide.Unknown, 123, "ALPACA", "N")
        {
            Origin = new("sip", monday, "123", "A")
        };
        var before = new TradeAmendment(at.AddSeconds(1), "PREF", "sip", monday.AddDays(-1),
            "N", "A", "123", 25, 1000, null, "correction", "127", 24.75m, 800);
        var after = before with { TradingDate = monday };
        var first = at.AddSeconds(2);
        var received = simultaneous ? first : first.AddSeconds(1);
        var expected = simultaneous && string.CompareOrdinal(before.Identity(), after.Identity()) > 0
            ? after.Identity() : before.Identity();
        var receipts = new[] { (before, first), (after, received) };
        foreach (var order in new[] { receipts, receipts.Reverse().ToArray() })
        {
            var lifecycle = new TradeLifecycle();
            lifecycle.Add(source, order[0].Item1, order[0].Item2).Should().BeTrue();
            lifecycle.Add(source, order[1].Item1, order[1].Item2).Should().BeFalse();
            var result = lifecycle.Resolve(source, print);
            result.LastAmendmentId.Should().Be(expected);
            result.Effective!.Origin!.AmendmentId.Should().Be(expected);
            result.Effective.Origin.AmendmentKnownAt.Should().Be(first);
        }
    }
}
