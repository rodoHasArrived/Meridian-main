using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.SecurityMaster;
using Meridian.Domain.Collectors;
using Meridian.Domain.Models;
using Meridian.Tests.TestHelpers;
using Xunit;

namespace Meridian.Tests;

/// <summary>
/// The trade and depth collectors tell the live market stream when what a reader sees has changed,
/// and never let that signal interrupt ingestion.
/// </summary>
public sealed class CollectorUpdateNotifierTests
{
    private static readonly DateTimeOffset At = new(2026, 7, 1, 14, 30, 0, TimeSpan.Zero);

    [Fact]
    public void AcceptedTrade_Notifies_AndARejectedOneDoesNot()
    {
        var notifier = new RecordingNotifier();
        var collector = new TradeDataCollector(new TestMarketEventPublisher(), updates: notifier);

        collector.OnTrade(Trade(sequence: 2));
        collector.OnTrade(Trade(sequence: 1));

        notifier.Trades.Should().Equal("SPY");
    }

    [Fact]
    public void TradeCorrection_Notifies()
    {
        var notifier = new RecordingNotifier();
        var collector = new TradeDataCollector(new TestMarketEventPublisher(), updates: notifier);
        var day = new DateOnly(2026, 7, 1);
        collector.OnTrade(Trade(sequence: 0, source: "ALPACA") with { Origin = new("sip", day, "123", "A") });
        notifier.Trades.Clear();

        collector.OnAmendment("ALPACA", new TradeAmendment(
            At.AddSeconds(1), "SPY", "sip", day, "NYSE", "A", "123", 450m, 10, null, "correction", "127", 449m, 10));

        collector.GetRecentTrades("SPY").Should().ContainSingle().Which.Price.Should().Be(449m);
        notifier.Trades.Should().Equal("SPY");
    }

    [Fact]
    public void Depth_NotifiesOnAChange_OnARejectedUpdateThatMarksTheBookStale_AndOnReset()
    {
        var notifier = new RecordingNotifier();
        var collector = new MarketDepthCollector(new TestMarketEventPublisher(), requireExplicitSubscription: false, notifier);

        collector.OnDepth(Depth(position: 0));
        notifier.Depth.Should().Equal("SPY");

        collector.OnDepth(Depth(position: 9));
        collector.IsSymbolStreamStale("SPY").Should().BeTrue();
        notifier.Depth.Should().HaveCount(2);

        collector.ResetSymbolStream("SPY");
        notifier.Depth.Should().HaveCount(3);
    }

    [Fact]
    public void ThrowingNotifier_DoesNotInterruptIngestion()
    {
        var publisher = new TestMarketEventPublisher();
        var trades = new TradeDataCollector(publisher, updates: new ThrowingNotifier());
        var depth = new MarketDepthCollector(publisher, requireExplicitSubscription: false, new ThrowingNotifier());

        trades.TryOnTrade(Trade(sequence: 1)).Should().BeTrue();
        depth.OnDepth(Depth(position: 0));

        trades.GetRecentTrades("SPY").Should().ContainSingle();
        depth.GetCurrentSnapshot("SPY")!.Bids.Should().ContainSingle();
    }

    private static MarketTradeUpdate Trade(long sequence, string source = "TEST") =>
        new(At, "SPY", 450m, 10, AggressorSide.Buy, sequence, "S1", "NYSE", Source: source);

    private static MarketDepthUpdate Depth(ushort position) =>
        new(At, "SPY", position, DepthOperation.Insert, OrderBookSide.Bid, 450m, 100m, StreamId: "S1", Venue: "NYSE", Source: "TEST");

    private sealed class RecordingNotifier : IQuoteUpdateNotifier
    {
        public List<string> Trades { get; } = [];
        public List<string> Depth { get; } = [];
        public void NotifyQuoteChanged(string symbol)
        {
        }

        public void NotifyTradeChanged(string symbol) => Trades.Add(symbol);
        public void NotifyDepthChanged(string symbol) => Depth.Add(symbol);
    }

    private sealed class ThrowingNotifier : IQuoteUpdateNotifier
    {
        public void NotifyQuoteChanged(string symbol) => throw new InvalidOperationException("notifier boom");
        public void NotifyTradeChanged(string symbol) => throw new InvalidOperationException("notifier boom");
        public void NotifyDepthChanged(string symbol) => throw new InvalidOperationException("notifier boom");
    }
}
