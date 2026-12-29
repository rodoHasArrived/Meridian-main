using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Xunit;

namespace Meridian.Tests.Providers;

public sealed partial class StreamingObservationIntegrityTests
{
    [Fact]
    public void CurrentPublication_UsesEarliestReceiptPerVersionAtEveryCutoff_ForEveryFileOrder()
    {
        // Bars yields A, B, then a replay of A. A source token proves a real return to
        // A. The replay of B at minute 5 cannot displace that fourth publication.
        var bars = Bars();
        var restored = bars[0] with
        {
            Payload = ((AggregateBarPayload)bars[0].Payload) with { ProviderRevision = "restore" },
            ReceivedAtUtc = Time.AddMinutes(4),
            ReceivedAtMonotonic = 4
        };
        var redelivery = bars[1] with { ReceivedAtUtc = Time.AddMinutes(5), ReceivedAtMonotonic = 5 };
        MarketEvent[] history = [.. bars, restored, redelivery];
        MarketEvent?[] expected = [null, bars[0], bars[1], bars[1], restored, restored];

        var orders = ArrivalOrders(history.Length).ToArray();
        orders.Should().HaveCount(120);
        foreach (var order in orders)
        {
            var observed = order.Select(index => history[index]).ToArray();
            for (var minute = 0; minute < expected.Length; minute++)
            {
                var selected = AggregateRevision.Current(observed, Time.AddMinutes(minute)).SingleOrDefault();
                selected.Should().Be(expected[minute], "the receipt cutoff is minute {0} in file order {1}",
                    minute, string.Join(',', order));
            }
        }
    }

    [Theory]
    [InlineData(false, 6, 1500, 37000)]
    [InlineData(true, 24, 1000, 25000)]
    public async Task AlpacaAmendments_ConvergeAcrossEveryArrivalAndReconnectOrder(
        bool cancelled, int expectedOrders, int expectedShares, int expectedNotional)
    {
        // IDs 123 → 127 → 135 describe one print at N. ID 123 at Q is unrelated.
        const string next = """{"T":"c","S":"PREF","x":"N","z":"A","oi":127,"op":24.75,"os":800,"ci":135,"cp":24,"cs":500,"t":"2026-12-07T14:30:08Z"}""";
        const string remove = """{"T":"x","S":"PREF","x":"N","z":"A","i":135,"p":24,"s":500,"a":"C","t":"2026-12-07T14:30:10Z"}""";
        var otherVenue = Original.Replace("\"N\"", "\"Q\"", StringComparison.Ordinal);
        string[] messages = cancelled ? [Original, Correction, next, remove] : [Original, Correction, next];
        var orders = ArrivalOrders(messages.Length).ToArray();
        orders.Should().HaveCount(expectedOrders);
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        var sample = 0;
        foreach (var arrival in orders)
        {
            foreach (var replay in orders)
            {
                var symbol = FormattableString.Invariant($"P{++sample}");
                string ForSymbol(string message) => message.Replace("PREF", symbol, StringComparison.Ordinal);
                var first = arrival.Select(index => messages[index]).Prepend(otherVenue).Select(ForSymbol).ToArray();
                var second = replay.Select(index => ForSymbol(messages[index])).ToArray();
                await client.FrameAsync(first);
                AssertCurrent();
                await client.FrameAsync(second);
                AssertCurrent();

                void AssertCurrent()
                {
                    var prints = _trades.GetRecentTrades(symbol);
                    prints.Should().HaveCount(cancelled ? 1 : 2, "arrival order {0} and replay {1} describe the same prints",
                        string.Join(',', arrival), string.Join(',', replay));
                    prints.Single(t => t.Venue == "Q").Origin!.TradeId.Should().Be("123");
                    if (!cancelled)
                        prints.Single(t => t.Venue == "N").Origin!.TradeId.Should().Be("135");
                    _stats.TryGet(symbol)!.Volume.Should().Be(expectedShares);
                    prints.Sum(t => t.Quantity * t.Price).Should().Be(expectedNotional);
                }
            }
        }

        _publisher.PublishedEvents.Count(e => e.Payload is Trade or TradeAmendment)
            .Should().Be(sample * (messages.Length + 1), "reconnection does not duplicate immutable source events");
    }

    private static IEnumerable<int[]> ArrivalOrders(int count)
    {
        if (count == 0)
        {
            yield return [];
            yield break;
        }
        foreach (var previous in ArrivalOrders(count - 1))
        {
            for (var position = 0; position < count; position++)
                yield return [.. previous[..position], count - 1, .. previous[position..]];
        }
    }
}
