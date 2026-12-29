using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Events;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>
/// A fill reads as booked only when a posted entry for it is in effect. Everything else keeps its own
/// name: waiting, failed, not booked with the exact quantity, or not checked when a source was not read.
/// </summary>
public sealed class OrderBookingProjectionTests
{
    private static readonly Guid Account = Guid.Parse("6f1d2a8e-3c4b-4b8e-9a51-0c2d7e3f9b10");
    private static readonly Guid Book = Guid.Parse("3d9b1f52-7f0e-4c6a-8d43-5b1f0c2a9e77");
    private static readonly DateTimeOffset T0 = new(2026, 12, 24, 14, 0, 0, TimeSpan.Zero);

    // Two executions of 40 and 60, reported the way brokers do: as cumulative quantities.
    private static readonly ExecutionReport First = Fill("exec-1", 40m, ExecutionReportType.PartialFill, OrderStatus.PartiallyFilled);
    private static readonly ExecutionReport Second = Fill("exec-2", 100m, ExecutionReportType.Fill, OrderStatus.Filled);
    private static readonly Guid FirstFill = PaperSessionFillRecord.ComputeCanonicalFillId(First);
    private static readonly Guid SecondFill = PaperSessionFillRecord.ComputeCanonicalFillId(Second);

    [Fact]
    public async Task PostedEntriesInEffect_ReadAsBookedWithTheirEntries()
    {
        var one = Posting(FirstFill, 40m);
        var two = Posting(SecondFill, 60m);

        var timeline = await ReadAsync(Handoff(), one, two);

        Step(timeline).Status.Should().Be("Recorded");
        Step(timeline).Detail.Should().Be("100 of 100 booked.");
        timeline.Booking!.UnbookedQuantity.Should().Be("0");
        timeline.Booking.Fills.Select(fill => (fill.FillId, fill.Quantity, fill.Status, fill.Entries.Single().JournalEntryId)).Should().BeEquivalentTo(
            new[]
            {
                ((Guid?)FirstFill, "40", "Booked", one.Entry.JournalEntryId),
                (SecondFill, "60", "Booked", two.Entry.JournalEntryId)
            });
    }

    [Fact]
    public async Task AFillWithNoEvidence_IsNotBookedForItsExactIncrement()
    {
        var timeline = await ReadAsync(Handoff(), Posting(FirstFill, 40m));

        Step(timeline).Status.Should().Be("NotRecorded");
        Step(timeline).Detail.Should().Be("40 of 100 booked. 60 not booked.");
        timeline.Booking!.UnbookedQuantity.Should().Be("60");
        timeline.Booking.Fills.Should().ContainSingle(fill => fill.FillId == SecondFill && fill.Quantity == "60" && fill.Status == "NotBooked");
    }

    [Fact]
    public async Task WaitingAndFailedFills_KeepTheirReason_AndAreNotBooked()
    {
        var timeline = await ReadAsync(Handoff(Held(FirstFill, 40m, null), Held(SecondFill, 60m, "The period is closed.")));

        Step(timeline).Status.Should().Be("Failed");
        timeline.Booking!.BookedQuantity.Should().Be("0");
        timeline.Booking.UnbookedQuantity.Should().Be("100");
        timeline.Booking.Fills.Single(fill => fill.FillId == FirstFill).Status.Should().Be("HandedOff");
        timeline.Booking.Fills.Single(fill => fill.FillId == SecondFill).Should().Match<OrderFillBookingDto>(fill =>
            fill.Status == "Failed" && fill.Detail.Contains("The period is closed."));
    }

    [Fact]
    public async Task ATradeEntryWhoseCommissionFailed_IsNotBookedYet()
    {
        var timeline = await ReadAsync(Handoff(Held(FirstFill, 40m, "Commission account is missing.")), Posting(FirstFill, 40m), Posting(SecondFill, 60m));

        var fill = timeline.Booking!.Fills.Single(row => row.FillId == FirstFill);
        fill.Status.Should().Be("Failed");
        fill.Detail.Should().Contain("Part of it is posted");
        timeline.Booking.BookedQuantity.Should().Be("60");
    }

    [Fact]
    public async Task AReversedEntryOrACommissionAlone_DoesNotBookTheFill()
    {
        var trade = Posting(FirstFill, 40m);
        var reversal = Record(LedgerJournalReversal.Reverse(trade.Entry, Guid.NewGuid(), T0.AddHours(1)));
        var commission = Posting(SecondFill, 60m, activity: "trade-commission");

        var timeline = await ReadAsync(Handoff(), trade, reversal, commission);

        timeline.Booking!.BookedQuantity.Should().Be("0");
        timeline.Booking.UnbookedQuantity.Should().Be("100");
        var reversed = timeline.Booking.Fills.Single(fill => fill.FillId == FirstFill);
        reversed.Status.Should().Be("NotBooked");
        reversed.Detail.Should().Be("The posted entry was reversed.");
        reversed.Entries.Single().ReversedBy.Should().Be(reversal.Entry.JournalEntryId);
        timeline.Booking.Fills.Single(fill => fill.FillId == SecondFill).Status.Should().Be("NotBooked");
    }

    [Fact]
    public async Task ARepeatedOrderIdOnAnotherAccount_NeverBooksThisOrder()
    {
        var other = Posting(Guid.NewGuid(), 100m, account: Guid.NewGuid());
        var foreignHandoff = Held(Guid.NewGuid(), 100m, "Another account's failure text.") with { FinancialAccountId = Guid.NewGuid().ToString("D") };

        var timeline = await ReadAsync(Handoff(foreignHandoff), other);

        timeline.Booking!.BookedQuantity.Should().Be("0");
        timeline.Booking.Fills.Should().OnlyContain(fill => fill.Status == "NotBooked" && fill.Entries.Count == 0);
        System.Text.Json.JsonSerializer.Serialize(timeline).Should()
            .NotContain("Another account").And.NotContain(other.Entry.JournalEntryId.ToString("D"));
    }

    [Fact]
    public async Task APostingThatNamesNoAccount_LeavesTheRestNotCheckedInsteadOfNotBooked()
    {
        var timeline = await ReadAsync(Handoff(), Posting(FirstFill, 40m), Posting(Guid.NewGuid(), 60m, noAccount: true));

        Step(timeline).Status.Should().Be("NotChecked");
        timeline.Booking!.UnbookedQuantity.Should().BeNull("an unknown quantity is not zero");
        timeline.Booking.Fills.Single(fill => fill.FillId == SecondFill).Status.Should().Be("NotChecked");
    }

    [Fact]
    public async Task AnUnreadableHandoff_NeverReadsAsNotBooked()
    {
        var timeline = await ReadAsync(new(TradeFillAccountingHandoffState.Unavailable, "unreadable", "scope", 0, []), Posting(FirstFill, 40m));

        Step(timeline).Status.Should().Be("NotChecked");
        timeline.Booking!.BookedQuantity.Should().Be("40");
        timeline.Booking.UnbookedQuantity.Should().BeNull();
    }

    [Fact]
    public async Task AnUnreadableLedger_IsNotCheckedAndKeepsItsErrorOutOfTheView()
    {
        var store = Substitute.For<ILedgerJournalStore>();
        store.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IReadOnlyList<LedgerJournalEntryRecord>>(new IOException("Host=secret-host")));

        var evidence = await new OrderBookingReader(Book, store, null, NullLogger.Instance).ReadAsync(Order());
        var timeline = OrderTimelineProjection.Project(Order(), null, T0, evidence);

        Step(timeline).Status.Should().Be("NotChecked");
        Step(timeline).Detail.Should().NotContain("secret-host");
        timeline.Booking.Should().BeNull();
    }

    [Fact]
    public async Task FillsKnownOnlyFromTheOrderStatus_AreNotCheckedRatherThanNotBooked()
    {
        var evidence = await ReadEvidenceAsync(Handoff());
        var statusOnly = Order() with { Events = [] };

        var timeline = OrderTimelineProjection.Project(statusOnly, null, T0, evidence);

        Step(timeline).Status.Should().Be("NotChecked");
        timeline.Booking!.Fills.Should().ContainSingle().Which.Should().Match<OrderFillBookingDto>(fill => fill.FillId == null && fill.Quantity == "100");
    }

    [Fact]
    public async Task MorePostedThanFilled_IsReportedAsADisagreement()
    {
        var timeline = await ReadAsync(Handoff(), Posting(FirstFill, 40m), Posting(SecondFill, 60m), Posting(Guid.NewGuid(), 25m));

        Step(timeline).Status.Should().Be("NotChecked");
        Step(timeline).Detail.Should().Contain("do not agree");
        timeline.Booking!.UnbookedQuantity.Should().BeNull();
    }

    [Fact]
    public async Task Reader_AsksOnlyForTheAuthorizedBook()
    {
        var store = Store();

        await new OrderBookingReader(Book, store, null, NullLogger.Instance).ReadAsync(Order());

        await store.Received().QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>());
        await store.DidNotReceive().QueryAsync(Arg.Is<LedgerJournalEntryQuery>(query => query.LedgerBookId != Book), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("trade-fill", "trade-commission")]
    [InlineData("trade-commission", "trade-fill")]
    public async Task UnionIncludesFillOnlyComponentEvenWhenOrderHasSameFill(string tagged, string fillOnly)
    {
        var first = Posting(FirstFill, 40m, tagged);
        var second = Posting(FirstFill, 40m, fillOnly, omitOrder: true);
        var result = await ReadAsync(Handoff(), first, second);
        var row = result.Booking!.Fills.Single(f => f.FillId == FirstFill);
        row.Entries.Select(e => e.JournalEntryId).Should().BeEquivalentTo(
            [first.Entry.JournalEntryId, second.Entry.JournalEntryId]);
        row.Status.Should().Be("Booked");
    }

    [Fact]
    public async Task CanonicalFillAloneCannotEstablishOwnership()
    {
        var result = await ReadAsync(Handoff(), Posting(FirstFill, 40m, noAccount: true, omitOrder: true));
        result.Booking!.BookedQuantity.Should().Be("0");
        result.Booking.UnbookedQuantity.Should().BeNull();
        result.Booking.Fills.Should().OnlyContain(f => f.Entries.Count == 0);
    }

    [Fact]
    public async Task ConflictingDuplicateJournalCannotBeCredited()
    {
        var first = Posting(FirstFill, 40m);
        var result = await ReadAsync(Handoff(), first, first with { PeriodId = Guid.NewGuid() });
        Step(result).Status.Should().Be("NotChecked");
    }

    private static OrderTimelineStepDto Step(OrderTimelineDto timeline) => timeline.Steps.Single(step => step.Stage == "Booking");

    private static async Task<OrderTimelineDto> ReadAsync(TradeFillAccountingHandoffStatus handoff, params LedgerJournalEntryRecord[] records) =>
        OrderTimelineProjection.Project(Order(), null, T0.AddMinutes(5), await ReadEvidenceAsync(handoff, records));

    private static Task<OrderBookingEvidence> ReadEvidenceAsync(TradeFillAccountingHandoffStatus handoff, params LedgerJournalEntryRecord[] records)
    {
        var source = Substitute.For<ITradeFillAccountingHandoffStatusSource>();
        source.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(handoff);
        return new OrderBookingReader(Book, Store(records), source, NullLogger.Instance).ReadAsync(Order());
    }

    /// <summary>Answers a query by the filters the reader uses, so a missing filter would leak a record.</summary>
    private static ILedgerJournalStore Store(params LedgerJournalEntryRecord[] records)
    {
        var store = Substitute.For<ILedgerJournalStore>();
        store.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var query = call.Arg<LedgerJournalEntryQuery>();
            return records.Where(record =>
                (query.FillId is null || record.Entry.Metadata.FillId == query.FillId)
                && (query.OrderId is null || record.Entry.Metadata.Tags?.GetValueOrDefault("source.orderId") == query.OrderId)
                && (query.SourceJournalEntryId is null || record.SourceJournalEntryId == query.SourceJournalEntryId)).ToArray();
        });
        return store;
    }

    private static TradeFillAccountingHandoffStatus Handoff(params TradeFillAccountingHandoffFill[] held) =>
        new(TradeFillAccountingHandoffState.Healthy, "", "scope", held.Length, []) { HeldFills = held };

    private static TradeFillAccountingHandoffFill Held(Guid fillId, decimal quantity, string? failure) =>
        new(fillId, "ord-1", Account.ToString("D"), quantity, TradeFillAccountingHandoffStage.LedgerPosting, T0, failure);

    private static LedgerJournalEntryRecord Posting(Guid fillId, decimal quantity, string activity = "trade-fill", Guid? account = null, bool noAccount = false, bool omitOrder = false)
    {
        var id = Guid.NewGuid();
        var amount = quantity * 10m;
        return Record(new JournalEntry(id, T0, activity,
        [
            new LedgerEntry(Guid.NewGuid(), id, T0, LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("AAPL")), amount, 0m, activity),
            new LedgerEntry(Guid.NewGuid(), id, T0, LedgerAccounts.Cash, 0m, amount, activity)
        ], new JournalEntryMetadata(ActivityType: activity, FillId: fillId,
            FinancialAccountId: noAccount ? null : (account ?? Account).ToString("D"),
            Tags: new Dictionary<string, string>
            {
                [omitOrder ? "other" : "source.orderId"] = "ord-1",
                ["tradeFill.quantity"] = quantity.ToString(System.Globalization.CultureInfo.InvariantCulture)
            })));
    }

    private static LedgerJournalEntryRecord Record(JournalEntry entry) => new(entry, Guid.NewGuid(), Guid.NewGuid(), null, null, 1, entry.Timestamp);

    private static ExecutionReport Fill(string executionId, decimal cumulative, ExecutionReportType type, OrderStatus status) => new()
    {
        OrderId = "ord-1",
        ExecutionId = executionId,
        ReportType = type,
        Symbol = "AAPL",
        Side = OrderSide.Buy,
        OrderStatus = status,
        OrderQuantity = 100m,
        FilledQuantity = cumulative,
        FillPrice = 10m,
        Timestamp = T0
    };

    private static JournalOrder Order() => new("ord-1", "default", Account, "AAPL", "Buy", "Filled", 100m, 100m, 10m, null, null, null,
        T0, T0,
        [
            new ExecutionJournalEntry(1, "report:1", "default", Account, "ord-1", "PartialFill", T0, Report: First),
            new ExecutionJournalEntry(1, "report:2", "default", Account, "ord-1", "Fill", T0.AddSeconds(1), Report: Second)
        ]);
}
