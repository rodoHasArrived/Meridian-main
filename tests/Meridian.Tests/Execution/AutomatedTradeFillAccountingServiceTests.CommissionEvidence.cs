using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Events;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Storage.Ledger;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.Execution;

public sealed partial class AutomatedTradeFillAccountingServiceTests
{
    [Fact]
    public async Task CommissionEvidence_RestartRetainsFailedSecondChargeWithoutRetryOrFalseAcknowledgement()
    {
        var account = Guid.NewGuid();
        using var fixture = new Fixture(financialAccountId: account.ToString("D"));
        var context = fixture.Context;
        var attempt = Guid.NewGuid();
        const string scope = "local-paper:paper";
        const string run = "run";
        const string strategy = "strategy";
        var book = (await fixture.Journals.GetLedgerBookAsync(context.LedgerBookId))! with { FundStructureNodeId = account };
        var period = new LedgerAccountingPeriod(context.PeriodId, book.LedgerBookId, 2026, 1, "January",
            new(2026, 1, 1), new(2026, 1, 31), "Open", fixture.Time, null, 0);
        var options = new TradeFillPostingStoreOptions(fixture.Root, context) { CompactionRecordThreshold = 1 };
        var view = new TradeFillInvestigation();
        WalTradeFillPostingStore Open()
        {
            var store = new WalTradeFillPostingStore(options, NullLogger<WalTradeFillPostingStore>.Instance);
            view.Attach(store);
            return store;
        }
        ExecutionJournalEntry Event(string id, decimal cumulative, decimal price, decimal commission)
        {
            var report = new ExecutionReport
            {
                ExecutionId = id,
                OrderId = "order-1",
                Symbol = "TEST",
                Side = OrderSide.Buy,
                OrderStatus = OrderStatus.PartiallyFilled,
                ReportType = ExecutionReportType.PartialFill,
                FilledQuantity = cumulative,
                OrderQuantity = 100,
                FillPrice = price,
                Commission = commission,
                Fees = 0,
                SlippageCost = 0,
                Timestamp = fixture.Time
            };
            return new(1, id, scope, account, report.OrderId, "PartialFill", fixture.Time, Report: report,
                State: new OrderState
                {
                    JournalAttemptId = attempt,
                    FundAccountId = account,
                    OrderId = report.OrderId,
                    Type = OrderType.Market,
                    Symbol = report.Symbol,
                    Side = report.Side,
                    Status = report.OrderStatus,
                    Quantity = 100,
                    StrategyId = strategy,
                    AccountingRunId = run,
                    AccountingSecurityId = fixture.SecurityId
                }, AttemptId: attempt);
        }
        var entries = new[] { Event("first", 40, 10, 2), Event("second", 70, 11, 1.50m) };
        var order = new JournalOrder("order-1", scope, account, "TEST", "Buy", "PartiallyFilled",
            100, 70, null, strategy, run, null, fixture.Time, fixture.Time, entries, attempt.ToString("N"));
        var fills = entries.Select((e, i) => fixture.Fill() with
        {
            FillId = PaperSessionFillRecord.ComputeCanonicalFillId(e.Report!),
            FilledQuantity = i == 0 ? 40 : 30,
            FillPrice = e.Report!.FillPrice!.Value,
            Commission = e.Report.Commission!.Value,
            Origin = new ExecutionFillOrigin(scope, order.OrderId, attempt, account, run, strategy, null,
                PaperSessionFillRecord.ComputeCanonicalHash(e.Report), e.Report.Commission, e.Report.Fees),
            StrategyId = strategy,
            AccountingRunId = run,
            RunId = run
        }).ToArray();
        var ids = fills.Select(f => f.FillId).ToArray();
        Task<TradeFillSnapshot?> Read() => view.CaptureAsync(context.LedgerBookId, account, strategy, run, ids, default);
        async Task<StrategyCommissionEvidence?> Inspect(TradeFillSnapshot snapshot, int index, JournalOrder? source = null,
            string tenant = "tenant-1", bool reversed = false)
        {
            var fill = fills[index];
            var cmd = fixture.Commands.Single(c => c.Journal.Entry.Metadata.FillId == fill.FillId);
            var rows = (await fixture.Journals.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: book.LedgerBookId)))
                .Where(r => r.Entry.Metadata.FillId == fill.FillId)
                .Select(r => new LedgerExecutionPosting(r, reversed ? Guid.NewGuid() : null)).ToArray();
            var receipt = new FillJournalReceipt(cmd.MutationBatchId, cmd.Journal.Entry.JournalEntryId,
                cmd.CanonicalFingerprint, rows.Select(r => r.Record.Entry.JournalEntryId).ToArray());
            var execution = new StrategyExecutionEvidence(fill.FillId, entries[index].EventId, fixture.Time, fixture.Time,
                index == 0 ? "40" : "30", "Shares", null, null, null, null, fixture.SecurityId, "NotChecked");
            return await TradeFillCommissionEvidence.ReadAsync(snapshot, tenant, "company", book, period, strategy,
                run, source ?? order, execution, receipt, rows, default);
        }

        (await Read()).Should().BeNull();
        Directory.Exists(fixture.Root).Should().BeFalse();
        await using var publisher = new AtomicTradeFillHandoffFailureStore(new(fixture.Root, context));
        view.Attach(publisher);
        await publisher.RetainAsync(fills[0], "synthetic");
        await publisher.MarkReplayedAsync(ids[0]);
        await using (var store = Open())
        {
            await store.AcceptAsync(fills[0]);
            var firstComponents = await fixture.Service.PostAsync(fills[0], context, fixture.SecurityId);
            await store.MarkPostedWithEvidenceAsync(ids[0], firstComponents.Select(TradeFillConfirmedComponent.From).ToArray());
            await store.AcceptAsync(fills[1]);
            fixture.FeeFailure = true;
            var fail = () => fixture.Service.PostAsync(fills[1], context, fixture.SecurityId);
            await fail.Should().ThrowAsync<IOException>();
            await store.RecordFailureAsync(ids[1], "fixture-private");
            var snapshot = (await Read())!;
            var first = (await Inspect(snapshot, 0))!;
            var second = (await Inspect(snapshot, 1))!;
            static decimal Amount(string? value) => decimal.Parse(value!, System.Globalization.CultureInfo.InvariantCulture);
            (Amount(first.TradeShares) + Amount(second.TradeShares)).Should().Be(70m);
            (Amount(first.ExpectedCash) + Amount(second.ExpectedCash)).Should().Be(-733.50m);
            (Amount(first.JournalCash) + Amount(second.JournalCash)).Should().Be(-732m);
            (Amount(first.PostedCommission) + Amount(second.PostedCommission)).Should().Be(2m);
            (Amount(first.ExpectedCommission) + Amount(second.ExpectedCommission)).Should().Be(3.50m);
            first.FullyBookedShares.Should().Be("40");
            // Preserve financial journal evidence but withhold the positive booking verdict
            // if the durable acknowledgment is missing or does not name every component.
            var acknowledgements = snapshot.Acknowledgements;
            snapshot.Acknowledgements = new Dictionary<Guid, TradeFillAcknowledgement>();
            var legacy = (await Inspect(snapshot, 0))!;
            legacy.FullyBookedShares.Should().BeNull();
            legacy.Handoff.Should().Be("Unknown");
            legacy.JournalCash.Should().Be("-402");
            var acknowledged = acknowledgements[ids[0]];
            snapshot.Acknowledgements = new Dictionary<Guid, TradeFillAcknowledgement>
            {
                [ids[0]] = acknowledged with { Components = acknowledged.Components.Take(1).ToArray() }
            };
            (await Inspect(snapshot, 0))!.FullyBookedShares.Should().BeNull();
            snapshot.Acknowledgements = acknowledgements;
            first.JournalCash.Should().Be("-402");
            second.TradeShares.Should().Be("30");
            second.FullyBookedShares.Should().Be("0");
            second.JournalCash.Should().Be("-330");
            second.ExpectedCash.Should().Be("-331.5");
            second.OutstandingCommission.Should().Be("1.5");
            second.Handoff.Should().Be("Failed");
            (await Inspect(snapshot, 1, order with
            {
                Events = [entries[0], entries[1] with { Report = entries[1].Report! with { OrderQuantity = 101 } }]
            })).Should().BeNull("the retained origin must match the whole report");
            (await Inspect(snapshot, 1, tenant: "other")).Should().BeNull();
            (await Inspect(snapshot, 1, reversed: true)).Should().BeNull();
            (await Inspect(snapshot, 1, order with { Scope = "local-paper:other" })).Should().BeNull();
            (await Inspect(snapshot, 1, order with
            {
                Events = [entries[0], entries[1] with
                { Report = entries[1].Report! with { Commission = 0m } }]
            })).Should().BeNull();
            (await view.CaptureAsync(Guid.NewGuid(), account, strategy, run, ids, default)).Should().BeNull();
            var foreign = (await view.CaptureAsync(book.LedgerBookId, Guid.NewGuid(), strategy, run, ids, default))!;
            foreign.Rows.Should().BeEmpty();
            (await Inspect(foreign, 1)).Should().BeNull();
        }

        await using var restarted = Open();
        (await Read()).Should().BeNull("the GET must never initialize a store");
        await restarted.LoadPendingAsync(); // isolated fixture owner only
        var original = File.ReadAllBytes(options.SnapshotPath);
        var restored = (await Read())!;
        var compacted = (await Inspect(restored, 0))!;
        compacted.JournalCash.Should().Be("-402");
        compacted.AttemptId.Should().BeNull();
        compacted.FullyBookedShares.Should().BeNull();
        var obligation = (await Inspect(restored, 1))!;
        obligation.OutstandingCommission.Should().Be("1.5");
        obligation.AttemptId.Should().Be(attempt.ToString("N"));
        obligation.Handoff.Should().Be("Failed");
        (await Inspect((await Read())!, 1)).Should().Be(obligation);
        File.ReadAllBytes(options.SnapshotPath).Should().Equal(original);
        fixture.Commands.Should().HaveCount(2);

        // Only the synthetic writer advances the fixture through fee commit and ACK.
        fixture.FeeFailure = false;
        var secondComponents = await fixture.Service.PostAsync(fills[1], context, fixture.SecurityId);
        var held = (await Inspect((await Read())!, 1))!;
        held.JournalCash.Should().Be("-331.5");
        held.OutstandingCommission.Should().Be("0");
        held.FullyBookedShares.Should().Be("0");
        await restarted.MarkPostedWithEvidenceAsync(ids[1], secondComponents.Select(TradeFillConfirmedComponent.From).ToArray());
        var completed = (await Read())!;
        restored.SameEvidence(completed).Should().BeFalse();
        (await Inspect(completed, 1))!.FullyBookedShares.Should().Be("30");
        await publisher.RetainAsync(fills[1], "not exposed");
        var conflict = (await Inspect((await Read())!, 1))!;
        conflict.FullyBookedShares.Should().NotBe("30");
        var failurePath = new TradeFillHandoffFailureStoreOptions(fixture.Root, context).SnapshotPath;
        File.Delete(failurePath);
        (await Inspect((await Read())!, 1))!.FullyBookedShares.Should().BeNull();
        File.Exists(failurePath).Should().BeFalse();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var cancelled = () => view.CaptureAsync(context.LedgerBookId, account, strategy, run, ids, cancellation.Token);
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        fixture.Commands.Should().HaveCount(2);
    }
}
