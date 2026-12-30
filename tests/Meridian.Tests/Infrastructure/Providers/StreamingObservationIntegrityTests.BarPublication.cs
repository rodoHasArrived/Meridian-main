using FluentAssertions;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Domain.Collectors;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Polygon;
using Xunit;

namespace Meridian.Tests.Providers;

public sealed partial class StreamingObservationIntegrityTests
{
    [Theory]
    [InlineData("b", "Minute", false)]
    [InlineData("u", "Minute", false)]
    [InlineData("d", "Day", false)]
    [InlineData("A", "Second", false)]
    [InlineData("AM", "Minute", false)]
    [InlineData("u", "Minute", true)]
    [InlineData("AM", "Minute", true)]
    public async Task DeclinedBar_IdentifiesTheGapAndContinuesWithTheNextPublication(
        string channel, string interval, bool declineNotice)
    {
        var publisher = new DeclineFirstBar(declineNotice);
        var quotes = new QuoteCollector(publisher);
        var trades = new TradeDataCollector(publisher, quotes);
        var polygon = channel is "A" or "AM";
        if (polygon)
        {
            await using var client = new PolygonMarketDataClient(publisher, trades, quotes,
                new PolygonOptions(SubscribeAggregates: true), maxReconnectAttempts: 0);
            client.SubscribeTrades(new("PREF"));
            var end = channel == "A" ? 1796653801000L : 1796653860000L;
            var item = $$"""{"ev":"{{channel}}","sym":"PREF","s":1796653800000,"e":{{end}},"o":25,"h":26,"l":24,"c":25,"v":1000,"vw":25,"n":10}""";
            client.ProcessTestMessage($"[{item},{item}]");
            client.GetConnectionDiagnosticsSnapshot().ParseFailures.Should().Be(0);
        }
        else
        {
            await using var client = new AlpacaFrameClient(trades, quotes);
            client.SubscribeTrades(new("PREF"));
            var item = $$"""{"T":"{{channel}}","S":"PREF","t":"2026-12-07T14:30:00Z","o":25,"h":26,"l":24,"c":25,"v":1000,"vw":25,"n":10}""";
            await client.FrameAsync(item, item);
            client.GetConnectionDiagnosticsSnapshot().ParseFailures.Should().Be(0);
        }

        publisher.Attempts.Select(e => e.Type).Should().Equal(
            MarketEventType.AggregateBar, MarketEventType.Integrity, MarketEventType.AggregateBar);
        publisher.Accepted.Where(AggregateRevision.IsStreaming).Should().ContainSingle();
        publisher.Accepted.Count(e => e.Type == MarketEventType.Integrity).Should().Be(declineNotice ? 0 : 1);
        var warning = publisher.Attempts[1];
        warning.Source.Should().Be(polygon ? MarketDataSources.Polygon : MarketDataSources.Alpaca);
        warning.Symbol.Should().Be("PREF");
        var notice = warning.Payload.Should().BeOfType<IntegrityEvent>().Which;
        notice.Severity.Should().Be(IntegritySeverity.Error);
        notice.Description.Should().Contain($"unpublished {interval} aggregate")
            .And.Contain("2026-12-07T14:30:00.0000000Z").And.Contain("Coverage uncertain");
    }

    private sealed class DeclineFirstBar(bool declineNotice) : IMarketEventPublisher
    {
        public List<MarketEvent> Attempts { get; } = [];
        public List<MarketEvent> Accepted { get; } = [];

        public bool TryPublish(in MarketEvent evt)
        {
            Attempts.Add(evt);
            if (Attempts.Count == 1 || declineNotice && evt.Type == MarketEventType.Integrity)
                return false;
            Accepted.Add(evt);
            return true;
        }
    }
}
