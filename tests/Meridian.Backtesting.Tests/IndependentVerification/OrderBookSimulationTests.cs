using System.Text.Json;
using FluentAssertions;
using FsCheck.Xunit;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.FillModels;
using Meridian.Backtesting.Portfolio;
using Meridian.Contracts.Domain.Enums;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.FSharp.Trading;
using Meridian.Storage;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Backtesting.Tests.IndependentVerification;

public sealed class OrderBookSimulationTests
{
    private static readonly DateOnly Day = new(2025, 1, 2);
    private static readonly DateTimeOffset At = new(2025, 1, 2, 15, 0, 0, TimeSpan.Zero);

    private static LOBSnapshot Snapshot() => new(At, "SPY",
        Bids: [new(OrderBookSide.Bid, 0, 99, 30), new(OrderBookSide.Bid, 1, 98, 10)],
        Asks: [new(OrderBookSide.Ask, 1, 102, 20), new(OrderBookSide.Ask, 0, 101, 5), new(OrderBookSide.Ask, 0, 101, 5)]);

    [Property(MaxTest = 1000, Replay = "20261226,411")]
    public void Shared_budget_priority_matches_a_stable_ranking_with_ties_and_mixed_symbols(int seed)
    {
        var random = new Random(seed);
        var orders = Enumerable.Range(0, random.Next(0, 64)).Select(i =>
        {
            var kind = (OrderType)random.Next(4);
            var symbol = i % 5 == 0 ? "OTHER" : "spy";
            return new Order(Guid.Empty, symbol, kind, random.Next(2) == 0 ? -1 : 1,
                kind is OrderType.Limit or OrderType.StopLimit ? random.Next(98, 102) : null,
                kind is OrderType.StopMarket or OrderType.StopLimit ? 100 : null, At.AddTicks(random.Next(3)));
        }).ToArray();
        var expected = Enumerable.Range(0, orders.Length)
            .Where(i => orders[i].Symbol == "spy")
            .OrderBy(i => orders[i].Type is OrderType.Limit or OrderType.StopLimit)
            .ThenBy(i => orders[i].Quantity < 0)
            .ThenBy(i => (orders[i].Quantity > 0 ? -1 : 1) * (orders[i].LimitPrice ?? 0m))
            .ThenBy(i => orders[i].SubmittedAt);
        ParticipationBudget.PriorityOrder(orders, "SPY").Should().Equal(expected);
    }

    [Fact]
    public void A_plan_retains_its_own_slices_across_later_plans_and_zero_size_fragments()
    {
        var lob = Snapshot() with
        {
            Asks = [new(OrderBookSide.Ask, 0, 100m, 0), new(OrderBookSide.Ask, 1, 101m, 5),
                new(OrderBookSide.Ask, 2, 101m, 5), new(OrderBookSide.Ask, 3, 102m, 3)]
        };
        var depth = SnapshotDepth.Prepare(lob, At, TimeSpan.Zero, 0, 1, 4);
        var buy = depth.Plan(true, 20, PriceConstraint.Market, 0, true);
        var sell = depth.Plan(false, 20, PriceConstraint.Market, 0, true);
        buy.Slices.Select(x => x.Price).Should().Equal(101m, 102m);
        buy.Slices.Select(x => x.Quantity).Should().Equal(10, 3);
        sell.Slices.Should().ContainSingle().Which.Price.Should().Be(99m);
        depth.Accept(buy.Slices[0]);
        depth.Plan(true, 20, PriceConstraint.Market, 0, true).Filled.Should().Be(3);
    }

    [Fact]
    public void Unsorted_fragments_share_one_queue_and_only_accepted_slices_move_depth()
    {
        var book = SnapshotDepth.Prepare(Snapshot(), At, TimeSpan.Zero, 0.1m, 0.5m, 2);
        var quote = book.Statistics!.Value;
        quote.SpreadBps.Should().Be(200);
        quote.MidPrice.Should().Be(100);
        quote.MicroPrice.Should().Be(100.5m);
        quote.TopImbalance.Should().Be(0.5m);
        quote.DepthImbalance.Should().Be(10m / 70m);
        quote.BidVwap.Should().Be(98.75m);
        quote.AskVwap.Should().Be(3050m / 30m);
        book.Plan(true, 14, PriceConstraint.Market, 0, false).Slices.Should().BeEmpty();
        var proposal = book.Plan(true, 20, PriceConstraint.Market, 0.01m, true);
        proposal.Status.Should().Be(SweepStatus.Partial);
        proposal.Slices.Select(s => s.Quantity).Should().Equal(4, 9);
        proposal.Vwap.Should().Be((4m * 101 + 9m * 102) / 13);
        proposal.SlippageBps.Should().BeApproximately(2200m / 13, 1e-12m);
        book.Accept(proposal.Slices[1]);
        var remaining = book.Plan(true, 20, PriceConstraint.Market, 0.01m, true);
        remaining.Filled.Should().Be(4);
        remaining.Vwap.Should().Be(101);
        Assert.Throws<InvalidOperationException>(() => book.Accept(proposal.Slices[1]));
        var sell = book.Plan(false, 10, PriceConstraint.Market, 0.01m, false);
        sell.Filled.Should().Be(10);
        sell.SlippageBps.Should().Be(100);
    }

    [Fact]
    public void Stale_future_locked_crossed_and_non_normal_observations_cannot_trigger_a_trade()
    {
        var lob = Snapshot();
        BookAdmission Check(LOBSnapshot s) => SnapshotDepth.Prepare(s, At, TimeSpan.Zero, 0, 1, 1).Admission;
        Check(lob with { Timestamp = At.AddTicks(1) }).Should().Be(BookAdmission.Future);
        Check(lob with { Timestamp = At.AddTicks(-1) }).Should().Be(BookAdmission.Stale);
        Check(lob with { MarketState = MarketState.Halted }).Should().Be(BookAdmission.OutsideSession);
        Check(lob with { Bids = [] }).Should().Be(BookAdmission.OneSided);
        Check(lob with { Bids = [new(OrderBookSide.Bid, 0, 101, 1)] }).Should().Be(BookAdmission.Locked);
        Check(lob with { Bids = [new(OrderBookSide.Bid, 0, 102, 1)] }).Should().Be(BookAdmission.Crossed);
        Check(lob with { Asks = lob.Bids }).Should().Be(BookAdmission.InvalidDepth);
    }

    [Fact]
    public void Unrepresentable_slippage_cannot_commit_a_partial_sweep()
    {
        var lob = Snapshot() with
        {
            Bids = [new(OrderBookSide.Bid, 0, 0.0001m, 1)],
            Asks = [new(OrderBookSide.Ask, 0, 0.0002m, 1), new(OrderBookSide.Ask, 1, 1000000000000000000000000m, 1)]
        };
        var depth = SnapshotDepth.Prepare(lob, At, TimeSpan.Zero, 0, 1, 2);
        depth.Admission.Should().Be(BookAdmission.Admitted);
        var proposal = depth.Plan(true, 2, PriceConstraint.Market, 0, true);
        proposal.Status.Should().Be(SweepStatus.Unrepresentable);
        proposal.Slices.Should().BeEmpty();
        proposal.Unfilled.Should().Be(2);
        var small = depth.Plan(true, 1, PriceConstraint.Market, 0, false);
        small.Status.Should().Be(SweepStatus.Complete);
        small.Vwap.Should().Be(0.0002m);
    }

    [Fact]
    public void Latency_never_spends_an_immediate_attempt_and_tick_recheck_prevents_partial_fill_or_kill()
    {
        var lob = Snapshot() with
        {
            Asks = [new(OrderBookSide.Ask, 0, 100, 5), new(OrderBookSide.Ask, 1, 100.03m, 5)]
        };
        var evt = MarketEvent.L2Snapshot(At, "SPY", lob, source: "TEST");
        var model = new OrderBookFillModel(new FixedCommissionModel(1), new Dictionary<string, decimal> { ["SPY"] = 0.05m });
        var policy = new OrderBookReplayPolicy(TimeSpan.FromMilliseconds(50), TimeSpan.Zero);
        var depth = model.Prepare(evt, policy)!;
        var order = new Order(Guid.Empty, "SPY", OrderType.StopLimit, 10, 100.03m, 100,
            At.AddMilliseconds(-49), TimeInForce.FillOrKill);
        var early = model.TryFillShared(order, evt, depth, policy.MinimumLatency, false, out var waiting);
        waiting.Should().BeNull();
        early.RemoveOrder.Should().BeFalse();
        early.UpdatedOrder.IsTriggered.Should().BeFalse();
        var eligible = order with { SubmittedAt = At.AddMilliseconds(-50) };
        var result = model.TryFillShared(eligible, evt, depth, policy.MinimumLatency, false, out var rejected);
        rejected!.Status.Should().Be(SweepStatus.PriceRejected);
        rejected.Filled.Should().Be(0);
        result.Fills.Should().BeEmpty();
        result.RemoveOrder.Should().BeTrue();
        result.UpdatedOrder.IsTriggered.Should().BeTrue();
        depth.Plan(true, 10, PriceConstraint.NewLimit(100.03m), 0.05m, true).Filled.Should().Be(5);
    }

    [Property(MaxTest = 1000, Replay = "20261229,823")]
    public void Competing_orders_cannot_overconsume_either_side(int a, int b, int c)
    {
        var depth = SnapshotDepth.Prepare(Snapshot(), At, TimeSpan.Zero, 0, 1, 2);
        bool buy = a % 2 == 0;
        long remaining = buy ? 30 : 40;
        foreach (int seed in new[] { a, b, c })
        {
            long request = 1 + (uint)seed % 45;
            bool partial = seed % 3 == 0;
            var plan = depth.Plan(buy, request, PriceConstraint.Market, 0.01m, partial);
            plan.Filled.Should().Be(!partial && remaining < request ? 0 : Math.Min(request, remaining));
            (plan.Filled + plan.Unfilled).Should().Be(request);
            foreach (var slice in plan.Slices)
                depth.Accept(slice);
            remaining -= plan.Filled;
        }
        remaining.Should().BeGreaterThanOrEqualTo(0);
    }

    [Theory]
    [InlineData(10000, 7, 7, 7, 3)]
    [InlineData(600, 10, 5, 0, 5)]
    public async Task Replay_uses_one_budget_refunds_refusals_and_records_assumptions(
        int cash, int first, int second, int firstFill, int secondFill)
    {
        var root = Directory.CreateTempSubdirectory("meridian-depth-");
        try
        {
            var directory = root.CreateSubdirectory("SPY");
            var lob = Snapshot() with { Asks = [new(OrderBookSide.Ask, 0, 100, 10)] };
            var evt = MarketEvent.L2Snapshot(At, "SPY", lob, source: "TEST");
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "SPY_l2snapshot_2025-01-02.jsonl"),
                JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions) + "\n");
            var engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance,
                new StorageCatalogService(root.FullName, new StorageOptions()));
            var account = new FinancialAccount(BacktestDefaults.DefaultBrokerageAccountId, "Cash",
                FinancialAccountKind.Brokerage, InitialCash: cash, Rules: new FinancialAccountRules(AllowMargin: false));
            var request = new BacktestRequest(Day, Day, Symbols: ["SPY"], DataRoot: root.FullName,
                Accounts: [account], CommissionKind: BacktestCommissionKind.Free, FillTiming: FillTiming.SameBar);
            var policy = new OrderBookReplayPolicy(TimeSpan.Zero, TimeSpan.Zero);
            var advanced = request with { OrderBookReplay = policy };
            request.ToRealismDescriptor().ToCanonicalString().Should().NotContain("shared-depth");
            var strategy = new Orders(first, second);
            var result = await engine.RunAsync(advanced, strategy);
            result.Fills.Where(x => x.OrderId == strategy.FirstId).Sum(x => x.FilledQuantity).Should().Be(firstFill);
            result.Fills.Where(x => x.OrderId == strategy.SecondId).Sum(x => x.FilledQuantity).Should().Be(secondFill);
            result.ToResolvedRealismDescriptor().OrderBookReplay.Should().Be(policy);
            result.ToResolvedRealismDescriptor().ToCanonicalString().Should().Contain("shared-depth-v1");
            (advanced with { OrderBookReplay = policy with { Participation = 0.5m } })
                .ToRealismDescriptor().ToCanonicalString().Should().NotBe(advanced.ToRealismDescriptor().ToCanonicalString());
            if (cash == 10000)
            {
                var legacy = await engine.RunAsync(request, new Orders(first, second));
                legacy.Fills.Sum(x => x.FilledQuantity).Should().Be(14);
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Future_depth_cannot_signal_and_pre_latency_observations_cannot_expire_a_day_order()
    {
        var root = Directory.CreateTempSubdirectory("meridian-arrival-");
        try
        {
            var directory = root.CreateSubdirectory("SPY");
            static string Book(DateTimeOffset at, DateTimeOffset observed) => JsonSerializer.Serialize(
                MarketEvent.L2Snapshot(at, "SPY", Snapshot() with { Timestamp = observed }, source: "TEST"),
                MarketDataJsonContext.HighPerformanceOptions);
            var tomorrow = At.AddDays(1);
            await File.WriteAllLinesAsync(Path.Combine(directory.FullName, "SPY_l2snapshot_2025-01-02.jsonl"),
            [
                Book(At.AddMinutes(-1), At.AddMinutes(4)), // impossible signal
                Book(At, At),
                Book(At.AddMilliseconds(100), At.AddMilliseconds(10)), // arrived late, observed too early
                Book(At.AddSeconds(4), At.AddSeconds(1)) // stale
            ]);
            await File.WriteAllLinesAsync(Path.Combine(directory.FullName, "SPY_l2snapshot_2025-01-03.jsonl"),
                [Book(tomorrow, tomorrow)]);
            var engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance,
                new StorageCatalogService(root.FullName, new StorageOptions()));
            var request = new BacktestRequest(Day, Day.AddDays(1), Symbols: ["SPY"], DataRoot: root.FullName,
                CommissionKind: BacktestCommissionKind.Free)
            {
                OrderBookReplay = new(TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(1))
            };
            var strategy = new Orders(1, 2, signalOnBook: true);
            var result = await engine.RunAsync(request, strategy);
            strategy.Observations.Should().Equal(At, At.AddMilliseconds(10), tomorrow);
            result.Fills.Select(x => x.FilledAt).Should().Equal(tomorrow, tomorrow);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed class Orders(long first, long second, bool signalOnBook = false) : IBacktestStrategy
    {
        public Guid FirstId { get; private set; }
        public Guid SecondId { get; private set; }
        public string Name => "Competing orders";
        public List<DateTimeOffset> Observations { get; } = [];
        public void Initialize(IBacktestContext ctx)
        {
            if (!signalOnBook)
                Place(ctx);
        }

        private void Place(IBacktestContext ctx)
        {
            FirstId = ctx.PlaceMarketOrder("SPY", first);
            SecondId = ctx.PlaceMarketOrder("SPY", second);
        }
        public void OnTrade(Trade trade, IBacktestContext ctx) { }
        public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }
        public void OnBar(HistoricalBar bar, IBacktestContext ctx) { }
        public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx)
        {
            Observations.Add(snapshot.Timestamp);
            if (signalOnBook && Observations.Count == 1)
                Place(ctx);
        }
        public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
        public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
        public void OnFinished(IBacktestContext ctx) { }
    }
}
