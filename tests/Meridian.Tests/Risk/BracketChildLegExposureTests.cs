using FluentAssertions;
using Meridian.Execution.PreTradeRisk;
using Meridian.Execution.Sdk;
using Meridian.Risk;
using Meridian.Risk.Rules;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Risk;

/// <summary>
/// Pins why <see cref="BracketChildLimbRule"/> reserves no exposure for a bracket's child legs at the
/// parent's own pre-trade check: under fill-bounded legs (each exit executes no more than the parent
/// filled, the sizing the backtest's contingent orders use and the shape broker brackets route), no
/// path through the parent and a leg reaches more gross exposure than the larger of the book the
/// order found and the book the parent's own check projected. And once the legs are registered as
/// working orders, the exposure snapshot reserves them for every later order.
/// </summary>
public sealed class BracketChildLegExposureTests
{
    private const string Symbol = "AAPL";
    private const decimal Mark = 10m;
    private const decimal OtherGross = 1_000m;

    /// <summary>A ceiling no projection here approaches, so the rule reports its projection rather than refusing.</summary>
    private const decimal UnreachableCeiling = 1_000_000_000m;

    public static TheoryData<long, OrderSide, long> ParentShapes()
    {
        var data = new TheoryData<long, OrderSide, long>();
        // Flat, long and short books; parents that open, add, reduce, flatten, and reverse.
        foreach (var position in new long[] { -150, -100, -50, 0, 50, 100, 150 })
        {
            foreach (var side in new[] { OrderSide.Buy, OrderSide.Sell })
            {
                foreach (var quantity in new long[] { 50, 100, 200, 300 })
                {
                    data.Add(position, side, quantity);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ParentShapes))]
    public async Task FillBoundedChildLegs_NeverProjectBeyondTheBookOrTheParentsOwnProjection(
        long position, OrderSide parentSide, long parentQuantity)
    {
        var rule = new GrossExposureRule(
            new BookAt(position), () => UnreachableCeiling, NullLogger<GrossExposureRule>.Instance);
        var currentGross = OtherGross + (Math.Abs(position) * Mark);
        var parent = (await rule.EvaluateAsync(Market(parentSide, parentQuantity))).ObservedValue!.Value;
        var bound = Math.Max(currentGross, parent);
        var direction = parentSide == OrderSide.Buy ? 1L : -1L;
        var childSide = parentSide == OrderSide.Buy ? OrderSide.Sell : OrderSide.Buy;

        foreach (var parentFill in new[] { 0L, parentQuantity / 2, parentQuantity })
        {
            var afterParent = position + (direction * parentFill);
            var afterParentRule = new GrossExposureRule(
                new BookAt(afterParent), () => UnreachableCeiling, NullLogger<GrossExposureRule>.Instance);
            foreach (var childFill in new[] { parentFill / 2, parentFill })
            {
                if (childFill == 0L)
                    continue;

                var projected = (await afterParentRule.EvaluateAsync(Market(childSide, childFill))).ObservedValue!.Value;

                projected.Should().BeLessThanOrEqualTo(
                    bound,
                    $"a {childSide} leg of {childFill} after a {parentSide} parent filled {parentFill} of {parentQuantity} "
                        + $"against a position of {position} must stay inside what the parent's check already admitted");
            }
        }
    }

    [Fact]
    public async Task ExitOfACoveringParent_RaisesExposureFromThePostFillBookButNotPastTheBookItFound()
    {
        // Short 100, a bracket buy of 50 covers half: its exits are sells that re-open the short.
        var currentGross = OtherGross + (100 * Mark);
        var afterParent = new GrossExposureRule(
            new BookAt(-50), () => UnreachableCeiling, NullLogger<GrossExposureRule>.Instance);

        var afterExit = (await afterParent.EvaluateAsync(Market(OrderSide.Sell, 50))).ObservedValue!.Value;

        afterExit.Should().BeGreaterThan(OtherGross + (50 * Mark), "the exit re-opens what the parent covered");
        afterExit.Should().Be(currentGross, "but only back to the book the order found");
    }

    [Fact]
    public void RegisteredChildLegs_ReserveExposureForLaterOrders()
    {
        // A flat book with an accepted bracket buy of 100 at 100, and the two exits the OMS
        // registered from the broker acknowledgement: take-profit sell at 110, stop-loss at 90.
        var aggregate = Substitute.For<IAggregatePortfolioService>();
        aggregate.GetAggregatedPositions(null).Returns([]);
        var orderManager = Substitute.For<IOrderManager>();
        orderManager.GetExposureReservingOrders().Returns([
            Working("parent", OrderSide.Buy, OrderType.Limit, limitPrice: 100m),
            Working("take-profit", OrderSide.Sell, OrderType.Limit, limitPrice: 110m, parentOrderId: "parent"),
            Working("stop-loss", OrderSide.Sell, OrderType.StopMarket, stopPrice: 90m, parentOrderId: "parent"),
        ]);
        var provider = new AggregatePortfolioExposureProvider(aggregate.AsExposurePositionSource(), orderManagerAccessor: () => orderManager);

        var snapshot = provider.GetSnapshot();

        // Buys can reach +10,000; the two sells together can reach -20,000. The reserve covers
        // the worst fill subset, counting both sibling legs, so it over-reserves rather than under.
        snapshot.GrossExposure.Should().Be(20_000m);
        snapshot.GrossExposure.Should().BeGreaterThanOrEqualTo(
            10_000m, "no later order may treat the bracket as if only its parent were working");
    }

    private static OrderRequest Market(OrderSide side, long quantity) => new()
    {
        Symbol = Symbol,
        Side = side,
        Type = OrderType.Market,
        Quantity = quantity,
    };

    private static OrderState Working(
        string orderId,
        OrderSide side,
        OrderType type,
        decimal? limitPrice = null,
        decimal? stopPrice = null,
        string? parentOrderId = null) => new()
        {
            OrderId = orderId,
            Symbol = Symbol,
            Side = side,
            Type = type,
            Quantity = 100m,
            LimitPrice = limitPrice,
            StopPrice = stopPrice,
            ParentOrderId = parentOrderId,
            Status = OrderStatus.Accepted,
            CreatedAt = DateTimeOffset.UtcNow
        };

    /// <summary>One symbol held at <paramref name="position"/> beside unrelated exposure, marked at a fixed price.</summary>
    private sealed class BookAt(long position) : IPortfolioExposureProvider
    {
        public PortfolioExposureSnapshot GetSnapshot()
        {
            var symbolGross = Math.Abs(position) * Mark;
            return new PortfolioExposureSnapshot(
                GrossExposure: OtherGross + symbolGross,
                NetExposure: OtherGross + (position * Mark),
                PortfolioValue: 100_000m,
                SymbolExposures: new Dictionary<string, SymbolExposure>(StringComparer.OrdinalIgnoreCase)
                {
                    [Symbol] = new(Symbol, symbolGross, position, Mark, NetNotional: position * Mark),
                    ["OTHER"] = new("OTHER", OtherGross, 100, Mark, NetNotional: OtherGross),
                },
                AsOf: DateTimeOffset.UtcNow);
        }

        public decimal? TryGetReferencePrice(string symbol) => Mark;
    }
}
