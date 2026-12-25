using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Tests.Storage.Reporting;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Integration;

public sealed partial class StatementLedgerReconciliationPostgresTests
{
    [ReportingDatabaseFact]
    public async Task SavedLoanCash_OncePosted_PlacesTheRecordedCashAndClearsTheBankLine()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var db = await ScenarioDatabase.CreateAsync(ct, Bai2Scenario, bankEvidence: true, entityBook: true);
        var services = db.CreateServices();
        await services.Journals.AppendAsync(db.Journal(2500m, "credit"), ct);
        var loan = Guid.NewGuid().ToString("D");
        var receipt = Activity(db, 400m, "loan.principal-payment-applied", loan, new(2026, 5, 10));
        await services.Journals.AppendAsync(receipt, ct);
        var (reviews, adjustments, workbench, committed, item) = await BankCaseAsync(db, services, 250m, "deposit", null, ct);

        var review = await reviews.ReviewAsync(item, ct);
        review.BlockedReason.Should().BeNull();
        var proposal = review.Proposal!;
        var option = proposal.Settlements!.Should().ContainSingle().Subject;
        (option.Kind, option.OpenAmount).Should().Be(("Loan", "400"));
        var draft = (await adjustments.PrepareAsync(AccessScope, new(item.BreakId, item.Version, proposal.AccountingDate, item.AccountingPeriodId!,
            proposal.Currency, proposal.CashAccountPath, option.OffsetAccountPath, "Borrower notice checked.",
            ProposalFingerprint: proposal.Fingerprint, SettlementId: option.Id), "preparer", ct: ct)).Draft;
        draft.ValidationIssues.Should().NotContain(issue => issue.Severity == AccountingConfigurationValidationSeverityDto.Critical);
        await PostAsync(workbench, draft, ct);

        LoanCashSettlements.FindOpen(await BankJournalReviewAdapter.ReadLoanCashJournalsAsync(services.Journals, db.Book.LedgerBookId, PeriodEnd, ct))
            .Should().ContainSingle().Subject.OpenAmount.Should().Be(150m);
        var renewed = (await db.CreateServices().Runs.RenewBankComparisonAsync(committed, db.Scope, "bank-review", ct))!;
        renewed.RunId.Should().NotBe(committed.RunId);
        renewed.BreakCount.Should().Be(0, "the cash now sits on this bank account under the bank's own transaction");
    }

    [ReportingDatabaseFact]
    public async Task LoanCashMoves_NeverPlaceMoreThanTheRecordedActivityEvenWhenPostedTogether()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var db = await ScenarioDatabase.CreateAsync(ct, Bai2Scenario, bankEvidence: true, entityBook: true);
        var journals = db.CreateServices().Journals;
        var (loan, otherLoan) = (Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"));
        var receipt = Activity(db, 250m, "loan.principal-payment-applied", loan, new(2026, 5, 20));
        var drawdown = Activity(db, -900m, "loan.drawdown-booked", loan, new(2026, 5, 20));
        var accrual = Activity(db, 5m, "loan.daily-accrual-posted", otherLoan);
        var later = Activity(db, 70m, "loan.mixed-payment-applied", otherLoan, PeriodEnd);
        foreach (var write in new[] { receipt, drawdown, accrual, later, db.Journal(2500m, "credit") })
            await journals.AppendAsync(write, ct);

        // Only loans with recent cash activity are compared. Later entries on the same accounts are read for hand entries.
        var read = await BankJournalReviewAdapter.ReadLoanCashJournalsAsync(journals, db.Book.LedgerBookId, new(2026, 5, 20), ct);
        read.Select(record => record.Entry.JournalEntryId).Should().OnlyHaveUniqueItems()
            .And.Contain([receipt.Entry.JournalEntryId, drawdown.Entry.JournalEntryId]);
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
        // Reversing a move frees its cash. Once another bank line took it, the reversal cannot be undone.
        var first = Move(15m, receipt);
        await journals.AppendAsync(first, ct);
        var reversal = Move(-15m, receipt, tag: null) with { SourceJournalEntryId = first.Entry.JournalEntryId };
        await journals.AppendAsync(reversal, ct);
        await journals.AppendAsync(Move(15m, receipt), ct);
        await RefusedAsync(Move(15m, receipt, tag: null) with { SourceJournalEntryId = reversal.Entry.JournalEntryId }, "*5 of its cash left to place*");

        // Placed by hand since, the same cash cannot come back either, although the activity still has enough.
        var placed = Move(-20m, drawdown);
        await journals.AppendAsync(placed, ct);
        var undone = Move(20m, drawdown, tag: null) with { SourceJournalEntryId = placed.Entry.JournalEntryId };
        await journals.AppendAsync(undone, ct);
        var byHand = ByHand(-20m);
        await journals.AppendAsync(byHand, ct);
        await RefusedAsync(Move(-20m, drawdown, tag: null) with { SourceJournalEntryId = undone.Entry.JournalEntryId }, "*may already record this cash*");
        await journals.AppendAsync(ByHand(20m) with { SourceJournalEntryId = byHand.Entry.JournalEntryId }, ct);
        await journals.AppendAsync(Move(-20m, drawdown, tag: null) with { SourceJournalEntryId = undone.Entry.JournalEntryId }, ct);
        (await OpenAsync(drawdown)).Should().Be(-880m);

        // The other side must be a bank account's cash.
        await RefusedAsync(Move(-1m, drawdown, other: new LedgerAccount("Cash", LedgerAccountType.Asset, FinancialAccountId: otherLoan)), "*one bank account's cash*");
        await RefusedAsync(Move(-1m, drawdown, other: new LedgerAccount("Cash", LedgerAccountType.Asset)), "*one bank account's cash*");
        await journals.AppendAsync(Move(-380m, drawdown), ct);
        (await OpenAsync(drawdown)).Should().Be(-500m);

        // An entry made by hand cannot name the loan. It may be this cash, or have used part of it.
        await journals.AppendAsync(ByHand(-500m), ct);
        await RefusedAsync(Move(-500m, drawdown), "*may already record this cash*");
        await RefusedAsync(Move(-100m, drawdown), "*without naming the loan*");

        LedgerJournalEntryWrite ByHand(decimal amount) => With(db.Journal(amount), new LedgerAccount("Cash", LedgerAccountType.Asset,
            FinancialAccountId: db.AccountId.ToString("D")), new LedgerAccount("Cash", LedgerAccountType.Asset), metadata => metadata);

        async Task<decimal?> OpenAsync(LedgerJournalEntryWrite source) =>
            LoanCashSettlements.FindOpen(await BankJournalReviewAdapter.ReadLoanCashJournalsAsync(journals, db.Book.LedgerBookId, PeriodEnd, ct))
                .SingleOrDefault(cash => cash.JournalEntryId == source.Entry.JournalEntryId)?.OpenAmount;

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

        LedgerJournalEntryWrite Move(decimal amount, LedgerJournalEntryWrite source, string? tag = "source", LedgerAccount? other = null) => With(db.Journal(amount),
            other ?? new LedgerAccount("Cash", LedgerAccountType.Asset, FinancialAccountId: db.AccountId.ToString("D")),
            source.Entry.Lines.Single(line => line.Account.Name == "Cash").Account,
            metadata => metadata with
            {
                Tags = tag is null ? null : new Dictionary<string, string>
                { [LoanCashSettlements.LoanJournalTag] = tag == "source" ? source.Entry.JournalEntryId.ToString("D") : tag }
            });
    }

    // The harness builds an approved balanced entry on one account. This keeps its command and changes the lines.
    private static LedgerJournalEntryWrite Activity(ScenarioDatabase db, decimal amount, string activity, string loanId, DateOnly? date = null) => With(
        db.Journal(amount, tradeDate: date), new LedgerAccount("Cash", LedgerAccountType.Asset, FinancialAccountId: loanId),
        new LedgerAccount("Loan Principal", LedgerAccountType.Asset, FinancialAccountId: loanId),
        metadata => metadata with { ActivityType = activity, FinancialAccountId = loanId, Tags = new Dictionary<string, string> { ["loanId"] = loanId } })
        with
    { RuleId = activity };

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
