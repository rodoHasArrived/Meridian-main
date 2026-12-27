using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Execution.PaperMatching;
using Meridian.Execution.Sdk;
using Xunit;

namespace Meridian.Execution.Tests;

public sealed class PaperReplayTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private static readonly OrderRequest Buy = new()
    {
        ClientOrderId = "a",
        Quantity = 100,
        Symbol = "X",
        Side = OrderSide.Buy,
        Type = OrderType.Market
    };

    private static BboQuotePayload Quote(int ms, long size, decimal ask = 100) =>
        new(Start.AddMilliseconds(ms), "X", ask - 2, size, ask, size, ask - 1, 2, ms);

    [Theory]
    [InlineData("spread", 0, -202)]
    [InlineData("depth", 500, 199.4)]
    [InlineData("outage", 400, -201)]
    public void SyntheticComparisonReconcilesSpreadCostsAndInventory(string scenario, decimal ideal, decimal constrained)
    {
        var pair = PaperReplayLab.Synthetic(scenario, 0, 100);
        pair.Idealized.NetPnl.Should().Be(ideal);
        pair.Constrained.NetPnl.Should().Be(constrained);
        pair.PnlDifference.Should().Be(constrained - ideal);
        pair.Should().BeEquivalentTo(PaperReplayLab.Synthetic(scenario, 0, 100));
    }

    [Fact]
    public void OffTickAndInterruptedQuotesCannotExecuteImmediateOrdersLater()
    {
        var broker = new PaperReplaySession(new("X", TimeSpan.Zero));
        var immediate = Buy with { TimeInForce = TimeInForce.ImmediateOrCancel };
        broker.Submit(Start, immediate);
        broker.Observe(Quote(1, 200, 100.003m));
        broker.Submit(Start.AddMilliseconds(2), immediate with { ClientOrderId = "b" });
        broker.SetVenue(Start.AddMilliseconds(3), PaperVenueState.Halted);
        broker.Observe(Quote(4, 200));
        broker.SetVenue(Start.AddMilliseconds(5), PaperVenueState.Open);
        broker.Observe(Quote(6, 200));
        broker.Snapshot(100).Position.Should().Be(0);
        PaperReplayLab.Synthetic("spread", 0, 1).Constrained.Position.Should().Be(0);
    }

    [Fact]
    public void CancelAfterDifferentFillPathsPreservesTerminalAndPartialState()
    {
        var pair = PaperReplayLab.Compare("Cancel", 101, new("X", TimeSpan.Zero), broker =>
        {
            broker.Submit(Start, Buy);
            broker.Observe(Quote(1, 20));
            broker.Cancel(Start.AddMilliseconds(2), "a");
        });
        var ideal = pair.Idealized.Decisions.Last().Execution;
        ideal.ReportType.Should().Be(ExecutionReportType.CancelRejected);
        ideal.OrderStatus.Should().Be(OrderStatus.Filled);
        pair.Constrained.Decisions.Last().Execution.FilledQuantity.Should().Be(20);
        pair.Constrained.Decisions.Last().Execution.OrderStatus.Should().Be(OrderStatus.Cancelled);
    }

    [Fact]
    public void OnlyComparableProviderSequencesRefreshAtTheSameInstant()
    {
        var broker = new PaperReplaySession(new("X", TimeSpan.Zero, CommissionPerShare: 0.005m));
        broker.Submit(Start, Buy);
        var first = Quote(1, 1) with { BidPrice = 99.99m, IsProviderSequence = true, StreamId = "source" };
        broker.Observe(first);
        broker.Observe(first with { SequenceNumber = 2, IsProviderSequence = false });
        broker.Observe(first with { SequenceNumber = 2, StreamId = "other" });
        broker.Observe(first with { SequenceNumber = 2 });
        var result = broker.Snapshot(100);
        result.ExecutedShares.Should().Be(2);
        result.ExplicitCosts.Should().Be(0.01m);
        result.SpreadCost.Should().Be(0.01m);
    }

    [Fact]
    public void LatencyAndQueueAssumptionsChangeOutcomes()
    {
        var result = PaperReplayLab.Synthetic("depth", 200, 50).Constrained;
        result.Position.Should().Be(10);
        result.NetPnl.Should().Be(19.90m);
        result.Decisions.Last().Execution.OrderStatus.Should().Be(OrderStatus.Expired);
    }

    [Fact]
    public void FillOrKillIsAtomicAndIocCancelsOnlyTheBalance()
    {
        var broker = new PaperReplaySession(new("X", TimeSpan.Zero));
        broker.Submit(Start, Buy with { TimeInForce = TimeInForce.FillOrKill });
        broker.Submit(Start, Buy with { ClientOrderId = "b", TimeInForce = TimeInForce.ImmediateOrCancel });
        broker.Observe(Quote(1, 60));
        var reports = broker.Snapshot(101).Decisions.Select(d => d.Execution).Skip(2).ToArray();
        reports.Select(r => r.OrderStatus).Should().Equal(OrderStatus.Cancelled, OrderStatus.PartiallyFilled, OrderStatus.Cancelled);
        reports.Select(r => r.FilledQuantity).Should().Equal(0m, 60m, 60m);
        reports[1].LastFillQuantity.Should().Be(60);
    }

    [Fact]
    public void PriceThenArrivalAndAmendPriorityShareOneQuote()
    {
        var broker = new PaperReplaySession(new("X", TimeSpan.Zero));
        var limit = Buy with { Type = OrderType.Limit, LimitPrice = 101 };
        broker.Submit(Start, limit);
        broker.Submit(Start, limit with { ClientOrderId = "b" });
        broker.Submit(Start, limit with { ClientOrderId = "c", LimitPrice = 102 });
        broker.Amend(Start, "a", new() { NewQuantity = 80 });
        broker.Observe(Quote(1, 150));
        broker.Observe(Quote(1, 150));
        broker.Observe(Quote(0, 150));
        var result = broker.Snapshot(100);
        result.Position.Should().Be(150);
        result.Decisions.Where(d => d.Execution.LastFillQuantity.HasValue)
            .Select(d => d.Execution.OrderId).Should().Equal("c", "b");
        broker.Cancel(Start.AddMilliseconds(2), "b").Execution.FilledQuantity.Should().Be(50);
    }

    [Fact]
    public void StopRemainsTriggeredAcrossHaltAndPartialFills()
    {
        var broker = new PaperReplaySession(new("X", TimeSpan.Zero));
        broker.Submit(Start, Buy with { Type = OrderType.StopMarket, StopPrice = 100 });
        broker.Observe(Quote(1, 25));
        broker.SetVenue(Start.AddMilliseconds(2), PaperVenueState.Halted);
        broker.Observe(Quote(3, 100));
        broker.SetVenue(Start.AddMilliseconds(4), PaperVenueState.Open);
        broker.Observe(Quote(5, 100, 96));
        var last = broker.Snapshot(99).Decisions.Last();
        last.AveragePrice.Should().Be(97);
        last.Execution.LastFillQuantity.Should().Be(75);
        last.Execution.FilledQuantity.Should().Be(100);
    }

    [Fact]
    public void RejectedAmendmentAndDuplicateCannotReplaceWorkingOrder()
    {
        var broker = new PaperReplaySession(new("X", TimeSpan.Zero, Lot: 10));
        broker.Submit(Start, Buy);
        broker.Submit(Start, Buy).Execution.ReportType.Should().Be(ExecutionReportType.Rejected);
        broker.Amend(Start, "a", new() { NewQuantity = 99 })
            .Execution.ReportType.Should().Be(ExecutionReportType.ModificationRejected);
        broker.Observe(Quote(1, 105));
        broker.Snapshot(100).ExecutedShares.Should().Be(100);
    }

    [Fact]
    public void StopLimitWaitsForExecutableAskAfterTriggerAndNeverTradesAtSubmission()
    {
        var broker = new PaperReplaySession(new("X", TimeSpan.Zero));
        broker.Submit(Start, Buy with { Type = OrderType.StopLimit, StopPrice = 100, LimitPrice = 101 });
        broker.Observe(Quote(0, 100));
        broker.Observe(Quote(1, 100, 102));
        broker.Snapshot(100).Position.Should().Be(0);
        broker.Observe(Quote(2, 100, 98));
        broker.Snapshot(100).NetPnl.Should().Be(200);
    }

    [Fact]
    public void QuoteSidesHaveIndependentSizeAndSpreadIsNotChargedTwice()
    {
        var broker = new PaperReplaySession(new("X", TimeSpan.Zero, SlippageBps: 10));
        broker.Submit(Start, Buy);
        broker.Submit(Start, Buy with { ClientOrderId = "b", Side = OrderSide.Sell });
        broker.Observe(Quote(1, 100));
        var result = broker.Snapshot(100);
        result.ExecutedShares.Should().Be(200);
        result.Position.Should().Be(0);
        result.SpreadCost.Should().Be(200);
        result.ExplicitCosts.Should().Be(19.80m);
        result.NetPnl.Should().Be(-219.80m);
    }

    [Fact]
    public void AuctionDoesNotReopenClosedSessionForIdealizedOrders()
    {
        var pair = PaperReplayLab.Compare("Overnight", 100, new("X", TimeSpan.Zero), broker =>
        {
            broker.Submit(Start, Buy with { TimeInForce = TimeInForce.GoodTilCancelled });
            broker.SetVenue(Start, PaperVenueState.Closed);
            broker.SetVenue(Start.AddMilliseconds(1), PaperVenueState.Auction);
            broker.Observe(Quote(2, 100));
            broker.SetVenue(Start.AddMilliseconds(3), PaperVenueState.Open);
            broker.Observe(Quote(4, 100, 110));
        });
        pair.Idealized.NetPnl.Should().Be(-900);
        pair.Constrained.NetPnl.Should().Be(-1000);
    }

    [Fact]
    public void OfflineCancelRefusalKeepsOrderWorkingAndOnlyGtcSurvivesClose()
    {
        var broker = new PaperReplaySession(new("X", TimeSpan.Zero));
        broker.Submit(Start, Buy with { TimeInForce = TimeInForce.GoodTilCancelled });
        broker.Submit(Start, Buy with { ClientOrderId = "b" });
        broker.SetVenue(Start, PaperVenueState.BrokerOffline);
        broker.Cancel(Start, "a").Execution.ReportType.Should().Be(ExecutionReportType.CancelRejected);
        broker.Submit(Start, Buy with { ClientOrderId = "c" }).Execution.OrderStatus.Should().Be(OrderStatus.Rejected);
        broker.SetVenue(Start, PaperVenueState.Closed);
        broker.SetVenue(Start, PaperVenueState.Open);
        broker.Observe(Quote(1, 200));
        broker.Snapshot(100).Position.Should().Be(100);
    }
}
