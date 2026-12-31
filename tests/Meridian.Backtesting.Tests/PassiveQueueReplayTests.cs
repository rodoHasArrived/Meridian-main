using Meridian.Backtesting.Sdk;

namespace Meridian.Backtesting.Tests;

public sealed class PassiveQueueReplayTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private static readonly BacktestRequest Request = new(default, default, OrderBookQueueAheadFraction: 0.5m)
    {
        OrderBookReplay = new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5))
    };

    [Fact]
    public void SameTape_DistinguishesAssumptionsAndRetainsSeeds()
    {
        var at = Start.AddSeconds(1);
        QueueEvent[] tape =
        [
            new(1, Start, QueueEventKind.Add, 100, "a"),
            new(2, at, QueueEventKind.Add, 100, "b"),
            new(3, at, QueueEventKind.Cancel, 40, "a"),
            new(4, at, QueueEventKind.Trade, 70)
        ];
        var policies = Enum.GetValues<PassiveQueueModel>().Select(model => new PassiveQueuePolicy(model, 17)).ToArray();
        QueueOutcome[] Run() => PassiveQueueReplay.Compare(Request, Start, [100], tape, policies).ToArray();
        var results = Run();
        Assert.Equal(5, results.Select(x => x.Evidence.ToCanonicalString()).Distinct().Count());
        Assert.Equal(30, results[0].Unfilled);
        Assert.Equal(80, results[1].Unfilled);
        Assert.Equal(100, results[2].Unfilled);
        Assert.Equal(90, results[4].Unfilled);
        Assert.Equal(Run()[3].Fills.ToArray(), results[3].Fills.ToArray());
        Assert.Equal(17, results[3].Evidence.PassiveQueue!.Seed);
        Assert.Equal(90, results[3].Ahead + results[3].Behind);
        tape[2] = tape[2] with { OrderId = "b" };
        Assert.Empty(Run()[4].Fills);
        tape[3] = tape[3] with { OrderId = "b" };
        Assert.Throws<ArgumentException>(() => Run());
    }

    [Fact]
    public void LatencyAndUnknownEventsCannotFill_ChildrenShareParticipation()
    {
        var request = Request with { OrderBookReplay = Request.OrderBookReplay! with { Participation = 0.5m } };
        var result = Assert.Single(PassiveQueueReplay.Compare(request, Start, [3, 5],
        [
            new(1, Start, QueueEventKind.Trade, 100),
            new(2, Start.AddSeconds(1), QueueEventKind.Unknown, 100),
            new(3, Start.AddSeconds(1), QueueEventKind.Trade, 10)
        ], new PassiveQueuePolicy(PassiveQueueModel.Touch)));
        Assert.Equal(new long[] { 3, 2 }, result.Fills.Select(f => f.Quantity));
        Assert.All(result.Fills, f => Assert.Equal(3, f.Sequence));
        Assert.Equal(3, result.Unfilled);
        Assert.Equal(1, result.IgnoredEvents);
    }

    [Fact]
    public void DuplicateTradeFailsClosed()
    {
        var trade = new QueueEvent(1, Start.AddMinutes(1), QueueEventKind.Trade, 10);
        Assert.Throws<ArgumentException>(() => PassiveQueueReplay.Compare(Request, Start, [20],
            [trade, trade], new PassiveQueuePolicy(PassiveQueueModel.Touch)));
    }
}
