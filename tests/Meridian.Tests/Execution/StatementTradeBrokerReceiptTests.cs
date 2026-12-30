using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Execution;
using Meridian.Execution.Events;
using Meridian.Execution.Sdk;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Ledger;
using Meridian.FSharp.Ledger;
using Meridian.Storage.Ledger;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Execution;

public sealed class StatementTradeBrokerReceiptTests
{
    [Theory]
    [InlineData(5, 65)]
    [InlineData(0.00001, 1000)]
    public async Task ARealBrokerLotBookExplainsAnOrderWithoutCreatingLedgerLots(decimal quantity, decimal price)
    {
        var gross = quantity * price;
        var entity = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var account = accountId.ToString("D");
        var periodId = Guid.NewGuid();
        var at = new DateTimeOffset(2026, 1, 9, 16, 0, 0, TimeSpan.Zero);
        await using var host = new BrokerFillLedgerHarness(new()
        {
            Accounts = [new BrokerAccountOpeningLots { FinancialAccountId = account, AsOf = at.AddDays(-1), Lots = [] }]
        })
        {
            LedgerScopeSource = (_, _) => Task.FromResult(new BrokerFillLedgerScope("synthetic-entity", entity.ToString("D"), "USD"))
        };
        var fill = new TradeExecutedEvent(Guid.NewGuid(), "order-1", "AAPL", OrderSide.Buy, quantity, price, 1m, 0m, 0m, at, account)
        { AccountingEvidenceVersion = 1, BrokerActivityId = "broker-1" };
        await host.PostAsync(fill);
        (await host.PendingAsync()).Should().BeEmpty();
        var entries = (await host.LedgerAsync()).Journal.Select((entry, i) =>
            new LedgerJournalEntryRecord(entry, host.LedgerBookId, periodId, null, null, i + 1, entry.Timestamp)).ToArray();
        entries.Should().HaveCount(2);
        var trade = new AcceptedFinancialTransaction("broker-1", "v1", "run", "Synthetic broker", Guid.NewGuid(),
            new(StatementRecordKind.Transaction, account, "AAPL", quantity, price, -gross, "Buy", new(2026, 1, 9),
                Currency: "USD", FeesCommission: 1m, ExternalTransactionId: "broker-1"));
        var subject = new ClassificationSubject("tenant", "company", "synthetic-entity", host.LedgerBookId, accountId, entity);
        var book = new LedgerBookRecord(host.LedgerBookId, subject.FundProfileId, entity, FundStructureNodeKindDto.Entity,
            "Entity book", "USD", at, at);
        var period = new LedgerAccountingPeriod(periodId, host.LedgerBookId, 2026, 1, "2026-01", new(2026, 1, 1),
            new(2026, 1, 31), "Open", at, null, 0);
        var population = new ClassificationPopulation(new(subject, []), book, period, [trade], 0, false, []);
        async Task<ClassificationDecision> EvaluateAsync(LedgerJournalEntryRecord[] records)
        {
            var status = new ClassificationDisposition(population, [], records);
            await status.Trades.VerifyAsync(population, records, Substitute.For<ILedgerJournalStore>(), default);
            return status.Evaluate(trade);
        }
        var matched = await EvaluateAsync(entries);
        matched.Status.Should().Be(ClassificationStatus.Posted, matched.Explanation);
        matched.Trade.Should().BeEquivalentTo(new { FromOrder = true, Cash = -gross - 1m, Basis = gross, Fees = 1m });
        matched.Trade!.Journals.Should().HaveCount(2).And.OnlyContain(j => !j.MutationBatchId.HasValue);
        matched.Trade.Lots.Should().BeEmpty();
        var date = trade.Record.TradeDate;
        var net = new ReturnCashObservation("broker-1", date, -gross - 1m, "USD", "Purchase", true);
        var cash = TradeConfirmations.Classify([matched.Trade.Confirmation(net)], [net.TransactionId], [new(date, date)], [
            new(new("broker-1", date, -gross, "USD", "Trade", false), "AAPL"),
            new(new("fee-1", date, -1m, "USD", "Fee", false), "AAPL")
        ]);
        cash.Should().Equal(CashTreatment.ConfirmingCopy, CashTreatment.ConfirmingCopy);
        var mismatched = trade with { Record = trade.Record with { ExternalTransactionId = fill.FillId.ToString("D") } };
        var alternate = population with { Transactions = [mismatched] };
        var differentId = new ClassificationDisposition(alternate, [], entries);
        await differentId.Trades.VerifyAsync(alternate, entries, Substitute.For<ILedgerJournalStore>(), default);
        differentId.Evaluate(mismatched).Status.Should().NotBe(ClassificationStatus.Posted,
            "an internal GUID cannot override a different authoritative broker activity");

        var retained = entries.Single(e => e.Entry.Metadata.ActivityType == "trade-fill");
        var journal = retained.Entry;
        foreach (var field in new[] { "tradeFill.accountingEvidence.v1", "tradeFill.accountingEvidence" })
        {
            var labels = new Dictionary<string, string>(journal.Metadata.Tags!) { [field] = "unreadable" };
            var changed = new JournalEntry(journal.JournalEntryId, journal.Timestamp, journal.Description, journal.Lines,
                journal.Metadata with { Tags = labels });
            (await EvaluateAsync(entries.Select(e => e == retained ? e with { Entry = changed } : e).ToArray()))
                .Status.Should().Be(ClassificationStatus.CorrectionRequired);
        }
        (await EvaluateAsync([entries.Single(e => e.Entry.Metadata.ActivityType == "trade-fill")]))
            .Status.Should().Be(ClassificationStatus.CorrectionRequired);
    }
}
