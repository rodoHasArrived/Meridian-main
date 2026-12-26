using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Execution;
using Meridian.Execution.Adapters;
using Meridian.Execution.Interfaces;
using Meridian.Execution.PaperMatching;
using Meridian.Execution.Sdk;
using Meridian.FSharp.Trading;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using OrderSide = Meridian.Execution.Sdk.OrderSide;
using OrderType = Meridian.Execution.Sdk.OrderType;
using OrderStatus = Meridian.Execution.Sdk.OrderStatus;

namespace Meridian.Execution.Tests;

public sealed class ExecutionComparisonTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private static readonly ExecutionScenario Account = new("XYZ", 2000, 0, 0, Start.AddHours(1), 105, 0.01m, 100);
    private static readonly ExecutionAssumptions Policy = new(TimeSpan.Zero, TimeSpan.Zero, 0, 1, 2, 0);

    private static ExecutionFrame Frame(int second, decimal ask = 101, MarketState state = MarketState.Normal)
    {
        var time = Start.AddSeconds(second);
        return new(new LOBSnapshot(time, "XYZ", [new(OrderBookSide.Bid, 0, 99, 10)],
            [new(OrderBookSide.Ask, 0, ask, 4), new(OrderBookSide.Ask, 1, ask + 2, 4)],
            MarketState: state), time, null);
    }

    [Fact]
    public void Same_decisions_turn_a_profit_into_a_loss_after_latency()
    {
        ExecutionDecision[] tape = [new(Start, 10, 100)];
        ExecutionFrame[] frames = [Frame(1), Frame(2, 106)];
        var fast = ExecutionComparison.Run(Account, Policy, tape, frames);
        var slow = ExecutionComparison.Run(Account, Policy with
        {
            Latency = TimeSpan.FromSeconds(2),
            QueueAhead = 0.5m,
            FeePerShare = 0.25m
        }, tape, frames);

        fast.IdealProfit.Should().Be(50);
        fast.SimulatedProfit.Should().Be(24);
        fast.Decisions.Single().Vwap.Should().Be(102);
        fast.Decisions.Single().SpreadBps.Should().Be(200);
        fast.Decisions.Single().SlippageFromMidBps.Should().Be(200);
        slow.IdealProfit.Should().Be(50);
        slow.EndingShares.Should().Be(4);
        slow.SimulatedProfit.Should().Be(-9);
        slow.Shortfall.Should().Be(slow.Decisions.Sum(d => d.TradingCost + d.MissedProfit + d.Fees));
    }

    [Fact]
    public void Rejected_plans_preserve_depth_and_fifo_shares_a_single_budget()
    {
        var result = ExecutionComparison.Run(Account with { Reserved = 1596 }, Policy,
            [new(Start, 9, 100, FillOrKill: true), new(Start, 5, 100), new(Start, 3, 100, 101),
             new(Start, 3, 100, 101), new(Start, 1, 100, 101)], [Frame(1)]);
        result.Decisions.Select(d => d.Outcome).Should().Equal(ExecutionOutcome.NoExecutableDepth,
            ExecutionOutcome.InsufficientCash, ExecutionOutcome.Filled, ExecutionOutcome.Partial,
            ExecutionOutcome.NoExecutableDepth);
        result.Decisions.Select(d => d.SignedFill).Should().Equal(0, 0, 3, 1, 0);
        result.AvailableCash.Should().Be(0);
        result.SimulatedProfit.Should().Be(16);
    }

    [Fact]
    public void Unknown_settlement_preserves_equity_but_cannot_fund_a_buy()
    {
        var account = Account with { Cash = 0, Shares = 4 };
        ExecutionDecision[] orders = [new(Start, -4, 100), new(Start.AddSeconds(1), 3, 100)];
        var held = ExecutionComparison.Run(account, Policy, orders, [Frame(1), Frame(2)]);
        var released = ExecutionComparison.Run(account, Policy, orders,
            [Frame(1) with { ProceedsAvailable = Start.AddSeconds(2) }, Frame(2)]);
        held.Unsettled.Should().Be(396);
        held.AvailableCash.Should().Be(0);
        held.SimulatedProfit.Should().Be(-24);
        held.Decisions.Last().Outcome.Should().Be(ExecutionOutcome.InsufficientCash);
        released.AvailableCash.Should().Be(93);
        released.Unsettled.Should().Be(0);
        released.SimulatedProfit.Should().Be(-12);
        released.Shortfall.Should().Be(released.Decisions.Sum(d => d.TradingCost + d.MissedProfit + d.Fees));
    }

    [Theory]
    [InlineData(MarketState.Auction)]
    [InlineData(MarketState.Halted)]
    [InlineData(MarketState.Unknown)]
    public void Interruptions_do_not_roll_immediate_orders_to_a_later_book(MarketState state)
    {
        var result = ExecutionComparison.Run(Account, Policy, [new(Start, 1, 100)], [Frame(1, state: state), Frame(2)]);
        result.Decisions.Single().State.Should().Be(state);
        result.Decisions.Single().Admission.Should().Be(BookAdmission.OutsideSession);
        result.Decisions.Single().Vwap.Should().BeNull();
    }

    [Fact]
    public void No_lookahead_no_duplicate_liquidity_and_no_fabricated_price()
    {
        var stale = Frame(1) with { Observed = Start.AddSeconds(2) };
        var result = ExecutionComparison.Run(Account, Policy, [new(Start, 1, 100), new(Start.AddSeconds(2), 1, 100)],
            [Frame(0), stale]);
        result.Decisions.First().Admission.Should().Be(BookAdmission.Stale);
        result.Decisions.Last().Outcome.Should().Be(ExecutionOutcome.NoObservation);
        result.SimulatedProfit.Should().Be(0);
        Assert.Throws<ArgumentException>(() => ExecutionComparison.Run(Account, Policy, [], [Frame(1), Frame(1)]));
    }

    [Fact]
    public void Position_borrow_tick_and_participation_are_enforced()
    {
        var result = ExecutionComparison.Run(Account with { MaxShares = 2 }, Policy with { Participation = 0.5m },
            [new(Start, -1, 100), new(Start, 3, 100), new(Start, 1, 100, 101.005m), new(Start, 4, 100, 101)],
            [Frame(1)]);
        result.Decisions.Select(d => d.Outcome).Should().Equal(ExecutionOutcome.NoBorrow,
            ExecutionOutcome.PositionLimit, ExecutionOutcome.OffTick, ExecutionOutcome.Partial);
        result.EndingShares.Should().Be(2);
    }

    [Theory]
    [InlineData(OrderSide.Buy, 3, true)]
    [InlineData(OrderSide.Buy, 4, false)]
    [InlineData(OrderSide.Sell, 2, true)]
    [InlineData(OrderSide.Sell, 3, false)]
    public async Task Strict_market_tickets_check_executable_side_and_never_use_scaffold(OrderSide side, int size, bool covered)
    {
        var feed = Substitute.For<ILiveFeedAdapter>();
        var quote = BboQuotePayload.FromUpdate(Start, "XYZ", 99, 2, 101, 3, 1);
        feed.GetSnapshot("XYZ").Returns(new MarketDataSnapshot(quote, null, null));
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance,
            null, new PaperTradingGatewayOptions { RequireDisplayedMarketSize = true, AllowScaffoldMarketFills = true }, feed);
        var order = new OrderRequest { Side = side, Symbol = "XYZ", Type = OrderType.Market, Quantity = size };
        (await gateway.ValidateOrderAsync(order, CancellationToken.None)).IsValid.Should().Be(covered);
        (await gateway.SubmitOrderAsync(order)).OrderStatus.Should().Be(covered ? OrderStatus.Filled : OrderStatus.Rejected);
        foreach (var invalid in new[] { quote with { Symbol = "OTHER" }, quote with { BidSize = 0 },
                     quote with { AskPrice = 98 }, quote with { BidPrice = 101 } })
        {
            feed.GetSnapshot("XYZ").Returns(new MarketDataSnapshot(invalid, null, null));
            (await gateway.SubmitOrderAsync(order)).OrderStatus.Should().Be(OrderStatus.Rejected);
        }
        feed.GetSnapshot("XYZ").Returns(default(MarketDataSnapshot));
        (await gateway.SubmitOrderAsync(order)).OrderStatus.Should().Be(OrderStatus.Rejected);
        gateway.AllowsScaffoldMarketFills.Should().BeFalse();
    }
}
