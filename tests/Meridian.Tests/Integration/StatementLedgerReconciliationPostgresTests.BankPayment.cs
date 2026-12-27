using System.Text;
using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Plaid;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Ledger;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Services;
using Meridian.Tests.Storage.Reporting;
using Meridian.Ui.Shared.Services;
using NSubstitute;
using static Meridian.Tests.Contracts.FinancialSyncFixtures;

namespace Meridian.Tests.Integration;

public sealed partial class StatementLedgerReconciliationPostgresTests
{
    [ReportingDatabaseFact]
    public async Task SavedPayment_OncePosted_ReducesTheAccrualAndPostingRefusesToPayMoreThanIsOwed()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var db = await ScenarioDatabase.CreateAsync(ct, Bai2Scenario, bankEvidence: true, entityBook: true);
        var services = db.CreateServices();
        await services.Journals.AppendAsync(db.Journal(2500m, "credit"), ct);
        var payable = LedgerAccounts.AccruedExpensesPayableFor(db.Scope.FundProfileId);
        var accrual = Rewrite(db.Journal(-400m, tradeDate: new(2026, 5, 10)), payable, LedgerAccounts.FundOperatingExpenseFor(db.Scope.FundProfileId));
        await services.Journals.AppendAsync(accrual, ct);

        var (reviews, adjustments, workbench, committed, item) = await BankCaseAsync(db, services, -250m, "payment",
            new("accrued", "Liabilities:Accrued expenses", payable.Name, "Liability"), ct);
        var review = await reviews.ReviewAsync(item, ct);
        review.BlockedReason.Should().BeNull();
        var proposal = review.Proposal!;
        var option = proposal.Settlements!.Should().ContainSingle().Subject;
        option.OpenAmount.Should().Be("400");

        var draft = (await adjustments.PrepareAsync(AccessScope, new(item.BreakId, item.Version, proposal.AccountingDate, item.AccountingPeriodId!,
            proposal.Currency, option.OffsetAccountPath, proposal.CashAccountPath, "Invoice reference checked.",
            ProposalFingerprint: proposal.Fingerprint, SettlementId: option.Id), "preparer", ct: ct)).Draft;
        draft.ValidationIssues.Should().NotContain(issue => issue.Severity == AccountingConfigurationValidationSeverityDto.Critical);
        await PostAsync(workbench, draft, ct);

        (await OpenAsync()).Should().Be(150m);
        var renewed = (await db.CreateServices().Runs.RenewBankComparisonAsync(committed, db.Scope, "bank-review", ct))!;
        renewed.RunId.Should().NotBe(committed.RunId);
        renewed.BreakCount.Should().Be(0, "the payment journal names this bank account and transaction");

        // Posting itself holds the limit, whatever a caller checked earlier.
        await services.Journals.Awaiting(store => store.AppendAsync(Payment(151m), ct)).Should().ThrowAsync<LedgerValidationException>()
            .WithMessage("*150 left to pay*");
        await services.Journals.Awaiting(store => store.AppendAsync(Payment(10m, LedgerAccounts.ManagementFeePayableFor(db.Scope.FundProfileId)), ct))
            .Should().ThrowAsync<LedgerValidationException>();
        // A payment that names no accrual competes for the same balance.
        var outcomes = await Task.WhenAll(TryAsync(Payment(100m)), TryAsync(Payment(100m)));
        outcomes.Count(error => error is null).Should().Be(1);
        // The loser either sees the first payment, or PostgreSQL asks it to retry against the new balance.
        outcomes.Single(error => error is not null).Should().Match(error => error is LedgerValidationException ||
            error is Npgsql.PostgresException && ((Npgsql.PostgresException)error).SqlState == Npgsql.PostgresErrorCodes.SerializationFailure);
        await services.Journals.Awaiting(store => store.AppendAsync(Payment(100m), ct)).Should().ThrowAsync<LedgerValidationException>();
        (await OpenAsync()).Should().Be(50m);
        // Reversing a payment frees its amount. Once another payment used it, the reversal cannot be undone.
        var first = Payment(40m);
        await services.Journals.AppendAsync(first, ct);
        var reversal = Reverse(first);
        await services.Journals.AppendAsync(reversal, ct);
        var second = Payment(40m);
        await services.Journals.AppendAsync(second, ct);
        await services.Journals.Awaiting(store => store.AppendAsync(Rewrite(db.Journal(-40m), null, payable) with
        { SourceJournalEntryId = reversal.Entry.JournalEntryId }, ct)).Should().ThrowAsync<LedgerValidationException>().WithMessage("*cannot pay it again*");
        await services.Journals.AppendAsync(Reverse(second), ct);
        (await OpenAsync()).Should().Be(50m);
        // Paid by hand since, the same cash cannot come back either, although the accrual still has enough to pay.
        var small = Payment(5m);
        await services.Journals.AppendAsync(small, ct);
        var smallReversal = Reverse(small, 5m);
        await services.Journals.AppendAsync(smallReversal, ct);
        var byHand = Rewrite(db.Journal(-5m), null, payable);
        await services.Journals.AppendAsync(byHand, ct);
        await services.Journals.Awaiting(store => store.AppendAsync(Rewrite(db.Journal(-5m), null, payable) with
        { SourceJournalEntryId = smallReversal.Entry.JournalEntryId }, ct)).Should().ThrowAsync<LedgerValidationException>().WithMessage("*may already record this payment*");
        await services.Journals.AppendAsync(Reverse(byHand, 5m), ct);
        // A payment that belonged on another payable account can be moved there.
        await services.Journals.AppendAsync(Rewrite(db.Journal(-5m), null, LedgerAccounts.ManagementFeePayableFor(db.Scope.FundProfileId)) with
        { SourceJournalEntryId = small.Entry.JournalEntryId }, ct);
        (await OpenAsync()).Should().Be(50m);
        // Entered by hand, the payable carries no fund. It still pays the same accrual, and may be the same cash.
        await services.Journals.AppendAsync(Rewrite(db.Journal(-30m), null, new LedgerAccount(payable.Name, LedgerAccountType.Liability)), ct);
        (await OpenAsync()).Should().Be(20m);
        await services.Journals.AppendAsync(Rewrite(db.Journal(-10m), null, new LedgerAccount(payable.Name, LedgerAccountType.Liability)), ct);
        await services.Journals.Awaiting(store => store.AppendAsync(Payment(10m), ct)).Should().ThrowAsync<LedgerValidationException>()
            .WithMessage("*may already record this payment*");
        await services.Journals.AppendAsync(Rewrite(db.Journal(-10m), null, payable), ct);
        await services.Journals.Awaiting(store => store.AppendAsync(Payment(1m), ct)).Should().ThrowAsync<LedgerValidationException>();

        async Task<decimal> OpenAsync() => (await BankJournalReviewAdapter.ReadOpenPayablesAsync(services.Journals, db.Book.LedgerBookId, ct))
            .Should().ContainSingle().Subject.OpenAmount;

        LedgerJournalEntryWrite Payment(decimal amount, LedgerAccount? account = null) => Rewrite(db.Journal(-amount), null, account ?? payable,
            new Dictionary<string, string> { [PayableSettlements.AccrualTag] = accrual.Entry.JournalEntryId.ToString("D") });

        LedgerJournalEntryWrite Reverse(LedgerJournalEntryWrite payment, decimal amount = 40m) => Rewrite(db.Journal(amount), payable,
            payment.Entry.Lines.Single(line => line.Credit > 0m).Account) with
        { SourceJournalEntryId = payment.Entry.JournalEntryId };

        async Task<Exception?> TryAsync(LedgerJournalEntryWrite write)
        {
            try
            {
                await services.Journals.AppendAsync(write, ct);
                return null;
            }
            catch (Exception error)
            {
                return error;
            }
        }
    }

    // A funded bank account with one more line that the statement and the bank feed agree on and the ledger does not have.
    private static async Task<(BankJournalReviewAdapter Reviews, ReconciliationBreakAdjustmentService Adjustments, ManualJournalEntryWorkbenchService Workbench,
        StatementImportCommitResultDto Committed, ReconciliationBreakQueueItem Item)> BankCaseAsync(ScenarioDatabase db, Services services, decimal amount, string type,
        ChartOfAccountsNodeDto? offset, CancellationToken ct)
    {
        var accounts = new PostgresFundAccountService(db.BankStore!);
        var chart = Substitute.For<IAccountingConfigurationService>();
        chart.GetWorkspaceAsync(Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(new AccountingConfigurationWorkspaceDto(db.Scope.FundProfileId, db.Book.LedgerBookId, AccountingConfigurationStatusDto.Active,
                "active-v1", DateTimeOffset.UnixEpoch, [db.Book], offset is null ? [new("cash", "Assets:Cash", "Cash", "Asset")] : [new("cash", "Assets:Cash", "Cash", "Asset"), offset], [], [], [], [], TenantId: TenantId, CompanyId: CompanyId));
        var drafts = new InMemoryManualJournalEntryDraftStore();
        var workbench = new ManualJournalEntryWorkbenchService(drafts, chart, new InMemoryAccountingActionAuditStore(),
            journalStore: services.Journals, accountQueries: accounts);
        var fake = Substitute.For<IPlaidClient>();
        fake.SyncTransactionsAsync(Arg.Any<PlaidClientCredentials>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Page("one", added: [Row("credit", -2500m) with { Date = PeriodEnd }, Row("bank-1", -amount) with { Date = PeriodEnd }]));
        (await new FinancialSyncOrchestrator(db.BankStore!, accounts, fake).ExecuteAsync(
            new(new(TenantId, CompanyId, "plaid", "connection", "sandbox", "item", "transactions"), Guid.NewGuid(), "operator", "test", "v1",
                [new FinancialAccountBinding("bank", db.AccountId, db.EntityId, "USD")]),
            new("synthetic", "synthetic", PlaidEnvironmentDto.Sandbox), "synthetic",
            _ => Task.FromResult<IDisposable>(new MemoryStream()), null, null, ct)).Status.Should().Be(FinancialSyncStatus.Completed);
        var import = db.Command().Import with
        {
            Document = new StatementSourceDocument("bank.csv", Encoding.UTF8.GetBytes($"""
                transaction_date,amount,currency,transaction_type,description,closing_balance,transaction_id,statement_date
                2026-05-31,2500,USD,transaction,Funding,2500,credit,2026-05-31
                2026-05-31,{amount},USD,{type},Bank movement,{2500m + amount},bank-1,2026-05-31
                """), StatementBuiltInProfiles.BankCsvV1ProfileId, db.Scenario.ExternalAccountId),
            ConnectorId = CsvStatementConnector.ConnectorId,
            TenantId = TenantId,
            CompanyId = CompanyId,
            AccountingScope = db.Scope
        };
        var preview = await services.Imports.PreviewReviewAsync(import, ct);
        var committed = await services.Imports.CommitAsync(import with { ReviewId = preview.ReviewId }, ct);
        await services.Intake.PublishAsync("bank-review", committed, db.Scope, TenantId, CompanyId,
            "bank-operations", Institution, ["synthetic-statement"], ct);
        var reviews = new BankJournalReviewAdapter(services.Runs, services.Intake, chart, services.Queue, accounts, journals: services.Journals);
        var adjustments = new ReconciliationBreakAdjustmentService(services.Queue, drafts, workbench.SaveAutomatedDraftAsync,
            reviewBank: reviews.ReviewProposalAsync, prepareSettlement: reviews.PrepareSettlementAsync);
        var item = (await services.Queue.GetAllAsync(AccessScope, ct: ct)).Single(row => row.SourceImportId == committed.RunId);
        return (reviews, adjustments, workbench, committed, item);
    }

    private static async Task PostAsync(ManualJournalEntryWorkbenchService workbench, ManualJournalEntryDraftDto draft, CancellationToken ct)
    {
        var submitted = await workbench.SubmitApprovalAsync(new(draft.JournalEntryId, draft.FundProfileId, "preparer", draft.Version,
            Notes: "For review.", LedgerBookId: draft.LedgerBookId, TenantId: draft.TenantId, CompanyId: draft.CompanyId), ct);
        var approved = await ActAsync(submitted, JournalEntryLifecycleActionDto.Approve, "approval");
        (await ActAsync(approved, JournalEntryLifecycleActionDto.Post, "posting")).Status.Should().Be(ManualJournalEntryStatusDto.Posted);

        async Task<ManualJournalEntryDraftDto> ActAsync(ManualJournalEntryDraftDto entry, JournalEntryLifecycleActionDto action, string evidence) =>
            (await workbench.ApplyLifecycleActionAsync(new(entry.JournalEntryId, entry.FundProfileId, action, "reviewer", entry.Version,
                Notes: "Reviewed evidence.", EvidenceLinks:
                [$"/api/workstation/evidence/subjects/accounting-record/{evidence}/tenant/{TenantId}/company/{CompanyId}/ledger-book/{entry.LedgerBookId:D}/{entry.PeriodId}"],
                LedgerBookId: entry.LedgerBookId, TenantId: entry.TenantId, CompanyId: entry.CompanyId), ct)).JournalEntry;
    }

    // The harness posts cash against clearing. This keeps its approved command and changes the accounts.
    private static LedgerJournalEntryWrite Rewrite(LedgerJournalEntryWrite write, LedgerAccount? credit, LedgerAccount debit,
        Dictionary<string, string>? tags = null)
    {
        var entry = write.Entry;
        return write with
        {
            Entry = new JournalEntry(entry.JournalEntryId, entry.Timestamp, entry.Description, entry.Lines.Select(line => new LedgerEntry(
                line.EntryId, line.JournalEntryId, line.Timestamp, line.Debit > 0m ? debit : credit ?? line.Account, line.Debit, line.Credit, line.Description)).ToArray(),
                entry.Metadata with { FinancialAccountId = credit is null ? entry.Metadata.FinancialAccountId : null, Tags = tags })
        };
    }
}
