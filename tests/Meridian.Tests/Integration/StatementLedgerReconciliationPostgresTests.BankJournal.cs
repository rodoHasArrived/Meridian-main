using System.Text;
using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Plaid;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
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
    public async Task ReviewedCsvFeeWithAnIndependentFeedIsProposedOnceAndALateJournalInvalidatesTheProposal()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var db = await ScenarioDatabase.CreateAsync(ct, Bai2Scenario, bankEvidence: true);
        var services = db.CreateServices();
        using var target = new DurableLedgerPostingTarget(services.Journals);
        (await target.PostAsync(db.Journal(2500m, "credit"), ct)).WasAppended.Should().BeTrue();
        var (item, _) = await PublishMissingFeeAsync(db, services, ct);
        var restarted = db.CreateServices();
        var chart = BankFeeChart(db);
        var reviews = new BankJournalReviewAdapter(restarted.Runs, restarted.Intake, chart);
        var review = await reviews.ReviewAsync(item, ct);
        review.BlockedReason.Should().BeNull();
        review.Proposal!.CashSide.Should().Be(AccountingTemplateLineSideDto.Credit);
        decimal.Parse(review.Proposal.Amount, System.Globalization.CultureInfo.InvariantCulture).Should().Be(12.34m);
        review.Proposal.OffsetAccountPaths.Should().Equal("Expenses:Bank fees");
        (await reviews.ReviewAsync(item, ct)).Proposal!.Fingerprint.Should().Be(review.Proposal.Fingerprint);
        (await target.PostAsync(db.Journal(-12.34m, "fee-1"), ct)).WasAppended.Should().BeTrue();
        (await reviews.ReviewAsync(item, ct)).Proposal.Should().BeNull();
    }

    [ReportingDatabaseFact]
    public async Task SavedFeeProposal_OnceApprovedAndPosted_IsMatchedByTheNextComparison()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var db = await ScenarioDatabase.CreateAsync(ct, Bai2Scenario, bankEvidence: true);
        var services = db.CreateServices();
        using var target = new DurableLedgerPostingTarget(services.Journals);
        (await target.PostAsync(db.Journal(2500m, "credit"), ct)).WasAppended.Should().BeTrue();
        var (item, import) = await PublishMissingFeeAsync(db, services, ct);
        var chart = BankFeeChart(db);
        var reviews = new BankJournalReviewAdapter(services.Runs, services.Intake, chart);
        var drafts = new InMemoryManualJournalEntryDraftStore();
        var workbench = new ManualJournalEntryWorkbenchService(drafts, chart, new InMemoryAccountingActionAuditStore(),
            journalStore: services.Journals);
        var adjustments = new ReconciliationBreakAdjustmentService(services.Queue, drafts, workbench.SaveAutomatedDraftAsync,
            reviewBank: reviews.ReviewProposalAsync);
        var proposal = (await reviews.ReviewAsync(item, ct)).Proposal!;

        var draft = (await adjustments.PrepareAsync(AccessScope, new(item.BreakId, item.Version, proposal.AccountingDate,
            item.AccountingPeriodId!, proposal.Currency, proposal.OffsetAccountPaths.Single(), proposal.CashAccountPath,
            "Reviewed against the statement.", EntityId: db.EntityId.ToString("D"), ProposalFingerprint: proposal.Fingerprint),
            "preparer", ct: ct)).Draft;
        var submitted = await workbench.SubmitApprovalAsync(new(draft.JournalEntryId, draft.FundProfileId, "preparer", draft.Version,
            Notes: "Bank fee for review.", LedgerBookId: draft.LedgerBookId, TenantId: TenantId, CompanyId: CompanyId), ct);
        var approved = await ActAsync(submitted, JournalEntryLifecycleActionDto.Approve, "approval");
        (await ActAsync(approved, JournalEntryLifecycleActionDto.Post, "posting")).Status.Should().Be(ManualJournalEntryStatusDto.Posted);

        import.BreakCount.Should().Be(1);
        var restarted = db.CreateServices();
        var renewed = (await restarted.Runs.RenewBankComparisonAsync(import, db.Scope, "bank-fees-review", ct))!;
        renewed.RunId.Should().NotBe(import.RunId);
        renewed.BreakCount.Should().Be(0, "the posted fee is the bank's movement, with no date, type or amount conflict");
        (await restarted.Runs.GetAsync(renewed.RunId, ct))!.BankReview!.MatchedMovements.Should().Be(2);

        async Task<ManualJournalEntryDraftDto> ActAsync(ManualJournalEntryDraftDto entry, JournalEntryLifecycleActionDto action, string evidence) =>
            (await workbench.ApplyLifecycleActionAsync(new(entry.JournalEntryId, entry.FundProfileId, action, "reviewer", entry.Version,
                Notes: "Reviewed bank evidence.", EvidenceLinks:
                [$"/api/workstation/evidence/subjects/accounting-record/{evidence}/tenant/{TenantId}/company/{CompanyId}/ledger-book/{entry.LedgerBookId:D}/{entry.PeriodId}"],
                LedgerBookId: entry.LedgerBookId, TenantId: TenantId, CompanyId: CompanyId), ct)).JournalEntry;
    }

    [ReportingDatabaseFact]
    public async Task RenewedComparison_WhileTheFeeDraftIsUnposted_CannotDraftTheSameFeeAgain()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var db = await ScenarioDatabase.CreateAsync(ct, Bai2Scenario, bankEvidence: true);
        var services = db.CreateServices();
        using var target = new DurableLedgerPostingTarget(services.Journals);
        (await target.PostAsync(db.Journal(2500m, "credit"), ct)).WasAppended.Should().BeTrue();
        var (item, import) = await PublishMissingFeeAsync(db, services, ct);
        var chart = BankFeeChart(db);
        var reviews = new BankJournalReviewAdapter(services.Runs, services.Intake, chart);
        var drafts = new InMemoryManualJournalEntryDraftStore();
        var workbench = new ManualJournalEntryWorkbenchService(drafts, chart, new InMemoryAccountingActionAuditStore(),
            journalStore: services.Journals);
        var adjustments = new ReconciliationBreakAdjustmentService(services.Queue, drafts, workbench.SaveAutomatedDraftAsync,
            reviewBank: reviews.ReviewProposalAsync);
        var first = (await adjustments.PrepareAsync(AccessScope, await RequestAsync(item), "preparer", ct: ct)).Draft;

        // An unrelated posting changes the ledger evidence, so the next resume compares again.
        (await target.PostAsync(db.Journal(75m, "unrelated"), ct)).WasAppended.Should().BeTrue();
        var renewed = (await services.Runs.RenewBankComparisonAsync(import, db.Scope, "bank-fees-review", ct))!;
        await services.Intake.PublishAsync("bank-fees-review", renewed, db.Scope, TenantId, CompanyId,
            "bank-operations", Institution, ["synthetic-statement"], ct);
        var later = (await services.Queue.GetAllAsync(AccessScope, ct: ct)).Single(i => i.SourceImportId == renewed.RunId &&
            i.StatementEvidence?.Match.BankActivity?.Classifications?.SingleOrDefault()?.Category == "Bank fee");
        later.BreakId.Should().NotBe(item.BreakId);
        var request = await RequestAsync(later);

        await adjustments.Awaiting(a => a.PrepareAsync(AccessScope, request, "preparer", ct: ct))
            .Should().ThrowAsync<ReconciliationBreakAdjustmentConflictException>().WithMessage("*already records bank transaction fee-1*");
        (await drafts.ListAsync(db.Scope.FundProfileId, ct: ct)).Should().ContainSingle();

        // The fee now reaches the ledger another way, under the statement's own account number. The
        // comparison matches that name, so the saved draft must not book the fee twice.
        first.BankMovement!.ExternalAccountId.Should().Be(db.Scenario.ExternalAccountId);
        (await target.PostAsync(db.Journal(-12.34m, accountName: db.Scenario.ExternalAccountId), ct)).WasAppended.Should().BeTrue();
        (await workbench.ValidateDraftAsync(new(first, "preparer", LedgerBookId: first.LedgerBookId), ct))
            .ValidationIssues.Should().Contain(issue => issue.Code == "manual-je.bank-movement-duplicate");
        await workbench.Awaiting(w => w.SubmitApprovalAsync(new(first.JournalEntryId, first.FundProfileId, "preparer", first.Version,
            Notes: "Bank fee for review.", LedgerBookId: first.LedgerBookId, TenantId: TenantId, CompanyId: CompanyId), ct))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*critical validation*");

        async Task<PrepareReconciliationBreakAdjustmentRequest> RequestAsync(ReconciliationBreakQueueItem @case)
        {
            var review = await reviews.ReviewAsync(@case, ct);
            review.BlockedReason.Should().BeNull();
            var proposal = review.Proposal!;
            return new(@case.BreakId, @case.Version, proposal.AccountingDate, @case.AccountingPeriodId!, proposal.Currency,
                proposal.OffsetAccountPaths.Single(), proposal.CashAccountPath, "Reviewed against the statement.",
                EntityId: db.EntityId.ToString("D"), ProposalFingerprint: proposal.Fingerprint);
        }
    }

    private static IAccountingConfigurationService BankFeeChart(ScenarioDatabase db)
    {
        var service = Substitute.For<IAccountingConfigurationService>();
        var chart = new AccountingConfigurationWorkspaceDto(db.Scope.FundProfileId, db.Book.LedgerBookId,
            AccountingConfigurationStatusDto.Active, "active-v1", DateTimeOffset.UnixEpoch, [db.Book],
            [new("cash", "Assets:Cash", "Cash", "Asset"), new("fee", "Expenses:Bank fees", "Bank fees", "Expense")],
            [], [], [], [], TenantId: TenantId, CompanyId: CompanyId);
        service.GetWorkspaceAsync(db.Scope.FundProfileId, db.Book.LedgerBookId, Arg.Any<CancellationToken>(), TenantId, CompanyId)
            .Returns(chart);
        return service;
    }

    private static async Task<(ReconciliationBreakQueueItem Item, StatementImportCommitResultDto Import)> PublishMissingFeeAsync(
        ScenarioDatabase db, Services services, CancellationToken ct)
    {
        var bank = db.BankStore!;
        var scope = new FinancialSyncScope(TenantId, CompanyId, "plaid", "connection", "sandbox", "item", "transactions");
        var binding = new FinancialAccountBinding("bank", db.AccountId, db.EntityId, "USD");
        var fake = Substitute.For<IPlaidClient>();
        fake.SyncTransactionsAsync(Arg.Any<PlaidClientCredentials>(), Arg.Any<string>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>()).Returns(Page("one", added:
            [Row("credit", -2500m) with { Date = PeriodEnd }, Row("fee-1", 12.34m) with { Date = PeriodEnd }]));
        var sync = new FinancialSyncOrchestrator(bank, new PostgresFundAccountService(bank), fake);
        var synced = await sync.ExecuteAsync(new(scope, Guid.NewGuid(), "operator", "test", "v1", [binding]),
            new("synthetic", "synthetic", PlaidEnvironmentDto.Sandbox), "synthetic",
            _ => Task.FromResult<IDisposable>(new MemoryStream()), null, null, ct);
        synced.Status.Should().Be(FinancialSyncStatus.Completed);
        const string csv = """
            transaction_date,amount,currency,transaction_type,description,closing_balance,transaction_id,statement_date
            2026-05-31,2500,USD,transaction,Funding,2500,credit,2026-05-31
            2026-05-31,-12.34,USD,fee,Monthly maintenance fee,2487.66,fee-1,2026-05-31
            """;
        var request = db.Command().Import with
        {
            Document = new StatementSourceDocument("bank.csv", Encoding.UTF8.GetBytes(csv),
                StatementBuiltInProfiles.BankCsvV1ProfileId, db.Scenario.ExternalAccountId),
            ConnectorId = CsvStatementConnector.ConnectorId,
            TenantId = TenantId,
            CompanyId = CompanyId,
            AccountingScope = db.Scope
        };
        var review = await services.Imports.PreviewReviewAsync(request, ct);
        var committed = await services.Imports.CommitAsync(request with { ReviewId = review.ReviewId }, ct);
        committed.StatementPublication!.ReceiptId.Should().NotBeNull();
        await services.Intake.PublishAsync("bank-fees-review", committed, db.Scope, TenantId, CompanyId,
            "bank-operations", Institution, ["synthetic-statement"], ct);
        var items = await services.Queue.GetAllAsync(AccessScope, ct: ct);
        return (items.Single(i => i.StatementEvidence?.Match.BankActivity?.Classifications?.SingleOrDefault()?.Category == "Bank fee"),
            committed);
    }
}
