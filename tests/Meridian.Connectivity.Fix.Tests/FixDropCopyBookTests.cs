using FluentAssertions;
using Meridian.Execution.Sdk;
using QuickFix.Fields;
using Xunit;
using static Meridian.Connectivity.Fix.Tests.FixTestMessages;

namespace Meridian.Connectivity.Fix.Tests;

public sealed class FixDropCopyBookTests
{
    private static readonly DateTimeOffset Received = new(BaseTime.AddHours(1));
    private readonly FixExecutionReportAdmission _admission = new(Options());
    private readonly FixDropCopyBook _book = new();

    private FixBookOutcome Apply(QuickFix.Message message)
    {
        var result = _admission.Admit(message, Received);
        result.IsAdmitted.Should().BeTrue(result.RejectionReason);
        return _book.Apply(result.Record!, Received);
    }

    [Fact]
    public void Redelivery_WithSameContent_IsIdempotent()
    {
        Apply(Trade("E1", seq: 2)).Should().Be(FixBookOutcome.Applied);
        var resent = Trade("E1", seq: 2);
        resent.Header.SetField(new PossDupFlag(true));
        Apply(resent).Should().Be(FixBookOutcome.Duplicate);

        _book.GetFills(null, null).Should().ContainSingle();
        _book.GetCounts().Duplicates.Should().Be(1);
    }

    [Fact]
    public void SameExecId_WithDifferentEconomics_IsQuarantinedAndFirstVersionStands()
    {
        Apply(Trade("E1", lastQty: 100m));
        Apply(Trade("E1", lastQty: 1000m, seq: 7)).Should().Be(FixBookOutcome.ConflictingDuplicate);

        _book.GetFills(null, null).Single().Quantity.Should().Be(100m);
        _book.GetCounts().RecentQuarantine.Should().ContainSingle(q => q.Reason.Contains("different content"));
    }

    [Fact]
    public void Bust_RemovesTheNamedExecutionOnce()
    {
        Apply(Trade("E1", lastQty: 40m, cumQty: 40m, ordStatus: OrdStatus.PARTIALLY_FILLED));
        Apply(Trade("E2", lastQty: 60m, cumQty: 100m, seq: 3));
        Apply(Bust("E3", "E1", seq: 4)).Should().Be(FixBookOutcome.Applied);
        Apply(Bust("E3", "E1", seq: 4)).Should().Be(FixBookOutcome.Duplicate);

        _book.GetFills(null, null).Select(f => f.FillId).Should().Equal("E2");
    }

    [Fact]
    public void Correction_ReplacesTheNamedExecution()
    {
        Apply(Trade("E1", lastQty: 100m, lastPx: 25.50m));
        Apply(Correct("E2", "E1", lastQty: 100m, lastPx: 25.45m)).Should().Be(FixBookOutcome.Applied);

        var fill = _book.GetFills(null, null).Single();
        fill.FillId.Should().Be("E2");
        fill.Price.Should().Be(25.45m);
    }

    [Fact]
    public void BustOfUnknownOrAlreadyBustedExecution_IsQuarantined()
    {
        Apply(Bust("E9", "NOPE")).Should().Be(FixBookOutcome.ReferenceNotEffective);
        Apply(Trade("E1"));
        Apply(Bust("E2", "E1"));
        Apply(Bust("E3", "E1", seq: 8)).Should().Be(FixBookOutcome.ReferenceNotEffective);
        _book.GetFills(null, null).Should().BeEmpty();
    }

    [Fact]
    public void BustNamingAnotherOrdersExecution_IsQuarantined()
    {
        Apply(Trade("E1", orderId: "ORD-1"));
        Apply(Bust("E2", "E1", orderId: "ORD-2")).Should().Be(FixBookOutcome.ReferenceNotEffective);
        _book.GetFills(null, null).Should().ContainSingle();
    }

    [Fact]
    public void Window_IsHalfOpenOnTransactTime()
    {
        Apply(Trade("E1", transactTime: BaseTime));
        Apply(Trade("E2", orderId: "ORD-2", transactTime: BaseTime.AddMinutes(1), seq: 3));

        var at = new DateTimeOffset(BaseTime);
        _book.GetFills(at, at.AddMinutes(1)).Select(f => f.FillId).Should().Equal("E1");
        _book.GetFills(at.AddMinutes(1), null).Select(f => f.FillId).Should().Equal("E2");
    }

    [Fact]
    public void Orders_ReportLatestStateFromFirstSeenTime()
    {
        Apply(Status("E0", ExecType.NEW, OrdStatus.NEW));
        Apply(Trade("E1"));

        var (orders, omitted) = _book.GetOrders(null, null);
        omitted.Should().Be(0);
        var order = orders.Single();
        order.Status.Should().Be(OrderStatus.Filled);
        order.Type.Should().Be(OrderType.Limit);
        order.FilledQuantity.Should().Be(100m);
        order.CreatedAt.Should().Be(new DateTimeOffset(BaseTime.AddMinutes(-1)));
    }

    /// <summary>
    /// Scenario 10: seeded random execution streams with busts, corrections and redeliveries.
    /// An independently written oracle (net quantity and gross value per symbol and side from
    /// the scenario definition, not from FIX messages) must equal the book.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(42)]
    [InlineData(2026)]
    [InlineData(31337)]
    public void SeededStreams_WithRedeliveries_MatchIndependentOracle(int seed)
    {
        var scenario = SyntheticStream.Generate(seed, executions: 300);
        foreach (var message in scenario.Delivery)
        {
            var result = _admission.Admit(message, Received);
            result.IsAdmitted.Should().BeTrue(result.RejectionReason);
            _book.Apply(result.Record!, Received).Should().BeOneOf(FixBookOutcome.Applied, FixBookOutcome.Duplicate);
        }

        Totals(_book.GetFills(null, null)).Should().BeEquivalentTo(scenario.ExpectedTotals,
            $"seed {seed} must reproduce the oracle exactly");
        _book.GetFills(null, null).Select(f => f.FillId).Should().BeEquivalentTo(scenario.ExpectedEffectiveExecIds);
        _book.GetCounts().Duplicates.Should().Be(scenario.Redeliveries);
    }

    [Fact]
    public void Oracle_DetectsADoubleReportUnderANewExecId()
    {
        // Mutation evidence: a broker that re-reports a fill with a fresh ExecID is not a
        // duplicate to the book (it cannot be), so the comparison with the oracle must flag it.
        var scenario = SyntheticStream.Generate(5, executions: 50);
        foreach (var message in scenario.Delivery)
            _book.Apply(_admission.Admit(message, Received).Record!, Received);
        var first = _book.GetFills(null, null).First();
        var doubled = Trade("E-DOUBLE", orderId: first.OrderId!, side: first.Side == OrderSide.Buy ? Side.BUY : Side.SELL,
            lastQty: first.Quantity, lastPx: first.Price, symbol: first.Symbol, seq: 99_999);
        _book.Apply(_admission.Admit(doubled, Received).Record!, Received).Should().Be(FixBookOutcome.Applied);

        Totals(_book.GetFills(null, null)).Should().NotBeEquivalentTo(scenario.ExpectedTotals);
    }

    private static Dictionary<string, (decimal Quantity, decimal Value)> Totals(IEnumerable<BrokerageFillSnapshotDto> fills)
        => fills.GroupBy(f => $"{f.Symbol}/{f.Side}")
            .ToDictionary(g => g.Key, g => (g.Sum(f => f.Quantity), g.Sum(f => f.Quantity * f.Price)));
}

/// <summary>Seeded synthetic execution stream with its expected outcome computed independently.</summary>
internal sealed record SyntheticStream(
    IReadOnlyList<QuickFix.Message> Delivery,
    Dictionary<string, (decimal Quantity, decimal Value)> ExpectedTotals,
    IReadOnlyList<string> ExpectedEffectiveExecIds,
    int Redeliveries)
{
    private static readonly string[] Symbols = ["MSFT", "AAPL", "SPY", "TLT"];

    public static SyntheticStream Generate(int seed, int executions)
    {
        var random = new Random(seed);
        var effective = new Dictionary<string, (string Symbol, OrderSide Side, decimal Qty, decimal Px)>();
        var sequence = new List<QuickFix.Message>();
        ulong seq = 2;
        var nextId = 0;
        for (var i = 0; i < executions; i++)
        {
            var execId = $"X{seed}-{nextId++}";
            var symbol = Symbols[random.Next(Symbols.Length)];
            var side = random.Next(2) == 0 ? OrderSide.Buy : OrderSide.Sell;
            var qty = Math.Round((decimal)random.Next(1, 1_000_000) / 100m, 2);
            var px = Math.Round((decimal)random.Next(100, 5_000_000) / 10_000m, 4);
            var order = $"O{seed}-{i}";
            var fixSide = side == OrderSide.Buy ? Side.BUY : Side.SELL;
            sequence.Add(FixTestMessages.Trade(execId, orderId: order, side: fixSide, lastQty: qty, lastPx: px,
                cumQty: qty, orderQty: qty, symbol: symbol, seq: seq++));
            effective[execId] = (symbol, side, qty, px);

            var roll = random.NextDouble();
            if (roll < 0.10)
            {
                var bustId = $"X{seed}-{nextId++}";
                sequence.Add(FixTestMessages.Bust(bustId, execId, orderId: order, side: fixSide, symbol: symbol, seq: seq++));
                effective.Remove(execId);
            }
            else if (roll < 0.20)
            {
                var correctId = $"X{seed}-{nextId++}";
                var newPx = px + 0.01m;
                sequence.Add(FixTestMessages.Correct(correctId, execId, qty, newPx, orderId: order, side: fixSide, symbol: symbol, seq: seq++));
                effective.Remove(execId);
                effective[correctId] = (symbol, side, qty, newPx);
            }
        }

        // Redeliver a random 15% of messages later in the stream (as a resend would).
        var delivery = new List<QuickFix.Message>(sequence);
        var redeliveries = 0;
        foreach (var message in sequence)
        {
            if (random.NextDouble() >= 0.15)
                continue;
            var copy = new QuickFix.Message(message);
            copy.Header.SetField(new PossDupFlag(true));
            var at = random.Next(delivery.IndexOf(message) + 1, delivery.Count + 1);
            delivery.Insert(at, copy);
            redeliveries++;
        }

        var totals = effective.Values
            .GroupBy(e => $"{e.Symbol}/{e.Side}")
            .ToDictionary(g => g.Key, g => (g.Sum(e => e.Qty), g.Sum(e => e.Qty * e.Px)));
        return new SyntheticStream(delivery, totals, effective.Keys.ToArray(), redeliveries);
    }
}
