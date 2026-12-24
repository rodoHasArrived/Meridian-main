using FluentAssertions;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Tests.Storage.Reporting;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Integration;

public sealed partial class StatementLedgerReconciliationPostgresTests
{
    [ReportingDatabaseFact]
    public async Task LoanCashMoves_NeverPlaceMoreThanTheRecordedActivityEvenWhenPostedTogether()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var db = await ScenarioDatabase.CreateAsync(ct, Bai2Scenario, bankEvidence: true, entityBook: true);
        var journals = db.CreateServices().Journals;
        var (loan, otherLoan) = (Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"));
        var receipt = Activity(250m, "loan.principal-payment-applied", loan, new(2026, 5, 20));
        var drawdown = Activity(-900m, "loan.drawdown-booked", loan, new(2026, 5, 20));
        var accrual = Activity(5m, "loan.daily-accrual-posted", otherLoan);
        var later = Activity(70m, "loan.mixed-payment-applied", otherLoan, PeriodEnd);
        foreach (var write in new[] { receipt, drawdown, accrual, later, db.Journal(2500m, "credit") })
            await journals.AppendAsync(write, ct);

        // The review reads only loans with recent cash activity, and only what touched their cash.
        (await BankJournalReviewAdapter.ReadLoanCashJournalsAsync(journals, db.Book.LedgerBookId, new(2026, 5, 20), ct))
            .Select(record => record.Entry.JournalEntryId).Should().BeEquivalentTo([receipt.Entry.JournalEntryId, drawdown.Entry.JournalEntryId]);
        (await OpenAsync(receipt)).Should().Be(250m);
        (await OpenAsync(drawdown)).Should().Be(-900m);
        (await OpenAsync(accrual)).Should().BeNull();

        await journals.AppendAsync(Move(100m, receipt), ct);
        (await OpenAsync(receipt)).Should().Be(150m);
        await RefusedAsync(Move(151m, receipt), "*150 of its cash left to place*");
        await RefusedAsync(Move(10m, drawdown), "*does not cover*");
        await RefusedAsync(Move(5m, accrual), "*must name a posted loan drawdown or receipt*");
        await RefusedAsync(Move(10m, receipt, tag: Guid.NewGuid().ToString("D")), "*must name a posted loan drawdown or receipt*");
        await RefusedAsync(Move(10m, receipt, other: LedgerAccounts.AccruedExpensesPayableFor("fund")), "*only move its cash*");

        // Two bank lines compete for the same cash.
        var outcomes = await Task.WhenAll(TryAsync(Move(100m, receipt)), TryAsync(Move(100m, receipt)));
        outcomes.Count(error => error is null).Should().Be(1);
        outcomes.Single(error => error is not null).Should().Match(error => error is LedgerValidationException ||
            error is Npgsql.PostgresException && ((Npgsql.PostgresException)error).SqlState == Npgsql.PostgresErrorCodes.SerializationFailure);
        (await OpenAsync(receipt)).Should().Be(50m);
        // A move that names no activity uses the same cash.
        await journals.AppendAsync(Move(30m, receipt, tag: null), ct);
        (await OpenAsync(receipt)).Should().Be(20m);
        await journals.AppendAsync(Move(-900m, drawdown), ct);
        (await OpenAsync(drawdown)).Should().BeNull();

        async Task<decimal?> OpenAsync(LedgerJournalEntryWrite source) =>
            (await BankJournalReviewAdapter.ReadOpenLoanCashAsync(journals, db.Book.LedgerBookId, source.Entry.JournalEntryId, ct))?.OpenAmount;

        Task RefusedAsync(LedgerJournalEntryWrite write, string message) => journals.Awaiting(store => store.AppendAsync(write, ct))
            .Should().ThrowAsync<LedgerValidationException>().WithMessage(message);

        async Task<Exception?> TryAsync(LedgerJournalEntryWrite write)
        {
            try
            {
                await journals.AppendAsync(write, ct);
                return null;
            }
            catch (Exception error)
            {
                return error;
            }
        }

        // The harness builds an approved balanced entry on one account. These keep its command and change the lines.
        LedgerJournalEntryWrite Activity(decimal amount, string activity, string loanId, DateOnly? date = null) => With(
            db.Journal(amount, tradeDate: date), new LedgerAccount("Cash", LedgerAccountType.Asset, FinancialAccountId: loanId),
            new LedgerAccount("Loan Principal", LedgerAccountType.Asset, FinancialAccountId: loanId),
            metadata => metadata with { ActivityType = activity, FinancialAccountId = loanId, Tags = new Dictionary<string, string> { ["loanId"] = loanId } })
            with { RuleId = activity };

        LedgerJournalEntryWrite Move(decimal amount, LedgerJournalEntryWrite source, string? tag = "source", LedgerAccount? other = null) => With(db.Journal(amount),
            new LedgerAccount("Cash", LedgerAccountType.Asset, FinancialAccountId: db.AccountId.ToString("D")) is var bank && other is null ? bank : other!,
            source.Entry.Lines.Single(line => line.Account.Name == "Cash").Account,
            metadata => metadata with { Tags = tag is null ? null : new Dictionary<string, string>
                { [LoanCashSettlements.LoanJournalTag] = tag == "source" ? source.Entry.JournalEntryId.ToString("D") : tag } });
    }

    private static LedgerJournalEntryWrite With(LedgerJournalEntryWrite write, LedgerAccount cash, LedgerAccount contra,
        Func<JournalEntryMetadata, JournalEntryMetadata> metadata)
    {
        var entry = write.Entry;
        return write with
        {
            Entry = new JournalEntry(entry.JournalEntryId, entry.Timestamp, entry.Description, entry.Lines.Select(line => new LedgerEntry(line.EntryId,
                line.JournalEntryId, line.Timestamp, line.Account.Name == "Cash" ? cash : contra, line.Debit, line.Credit, line.Description)).ToArray(), metadata(entry.Metadata))
        };
    }
}
