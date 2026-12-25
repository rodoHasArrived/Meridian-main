using System.Text;
using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.Banking;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Plaid;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Ledger;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.Banking;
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
    public async Task SavedCapitalCallDeposit_OncePosted_ReducesTheCallAndIsMatchedByTheNextComparison()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var db = await ScenarioDatabase.CreateAsync(ct, Bai2Scenario, bankEvidence: true, entityBook: true);
        var bankingOptions = new BankingStoreOptions
        {
            ConnectionString = db.LedgerOptions.ConnectionString,
            Schema = db.LedgerOptions.SchemaName + "_bank"
        };
        await new BankingMigrationRunner(bankingOptions).EnsureMigratedAsync(ct);
        db.LedgerOptions.PrivateCapitalBankingSchema = bankingOptions.Schema;
        var banking = new PostgresBankingStore(bankingOptions);
        var bankSource = Substitute.For<IBankTransactionSource>();
        bankSource.GetBankTransactionsAsync(Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(call => banking.GetBankTransactionsAsync(call.Arg<Guid?>(), call.Arg<CancellationToken>()));
        var capital = new PostgresPrivateCapitalStore(db.LedgerOptions);
        var services = db.CreateServices();
        using var target = new DurableLedgerPostingTarget(services.Journals);
        (await target.PostAsync(db.Journal(2500m, "credit"), ct)).WasAppended.Should().BeTrue();
        var accounts = new PostgresFundAccountService(db.BankStore!);
        var chart = CapitalChart(db);
        var drafts = new InMemoryManualJournalEntryDraftStore();
        var workbench = new ManualJournalEntryWorkbenchService(drafts, chart, new InMemoryAccountingActionAuditStore(),
            journalStore: services.Journals, bankTransactionSource: bankSource, privateCapitalStore: capital, accountQueries: accounts);

        // The call itself follows its ordinary route: approved commitment, retained plan, posted issuance.
        var scope = PrivateCapitalAuthorityRules.NormalizeScope(new(TenantId, CompanyId, db.EntityId.ToString("D"),
            db.Scope.FundProfileId, db.Book.LedgerBookId, "USD"));
        var at = new DateTimeOffset(2026, 5, 2, 0, 0, 0, TimeSpan.Zero);
        await capital.SaveCommitmentDraftAsync(new("a", scope, 1, "investor-a", "capital-a", 1_000m, PeriodStart, PeriodStart, null, true,
            PrivateCapitalCommitmentApprovalStatus.Draft, ["evidence://commitment/a"], "preparer", at), 0, ct);
        await capital.ApproveCommitmentAsync(scope, "a", 1, "reviewer", "Subscription on file.", at, ct);
        var plan = new PrivateCapitalCallDto("call-1", scope, db.Period.PeriodId.ToString("D"), new(2026, 5, 10), new(2026, 5, 31), 600m,
            "Investments", "", [new("call-1:a", "a", 1, "investor-a", "capital-a", 600m, 1_000m, 400m)], "preparer", at);
        await capital.SaveCallAsync(plan with { PlanHash = PrivateCapitalCallPlanHash.Compute(plan) }, ct);
        var runner = new AutomatedJournalIntakeRunner(new AutomatedJournalDraftIntakeService(workbench, drafts, chart),
            new FeeScheduleAccrualEventProducer(), manualJournalWorkbench: workbench, privateCapitalStore: capital);
        var issued = await runner.RunCapitalCallIssuanceIntakeAsync(new(scope.FundProfileId, "USD", "preparer", "call-1", 600m,
            plan.NoticeDate, plan.DueDate, [new("a", "capital-a", "investor-a", 1_000m, PeriodStart, EvidenceLinks: ["evidence://commitment/a"])],
            Purpose: plan.Purpose, LedgerBookId: scope.LedgerBookId, PeriodId: plan.PeriodId, EntityId: scope.EntityId,
            TenantId: scope.TenantId, CompanyId: scope.CompanyId), ct);
        issued.ReadinessBlockers.Should().BeEmpty();
        await PostAsync(issued.Intake.Created.Single());

        var fake = Substitute.For<IPlaidClient>();
        fake.SyncTransactionsAsync(Arg.Any<PlaidClientCredentials>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Page("one", added: [Row("credit", -2500m) with { Date = PeriodEnd }, Row("dep-1", -250m) with { Date = PeriodEnd }]));
        (await new FinancialSyncOrchestrator(db.BankStore!, accounts, fake).ExecuteAsync(
            new(new(TenantId, CompanyId, "plaid", "connection", "sandbox", "item", "transactions"), Guid.NewGuid(), "operator", "test", "v1",
                [new FinancialAccountBinding("bank", db.AccountId, db.EntityId, "USD")]),
            new("synthetic", "synthetic", PlaidEnvironmentDto.Sandbox), "synthetic",
            _ => Task.FromResult<IDisposable>(new MemoryStream()), null, null, ct)).Status.Should().Be(FinancialSyncStatus.Completed);
        var import = db.Command().Import with
        {
            Document = new StatementSourceDocument("bank.csv", Encoding.UTF8.GetBytes("""
                transaction_date,amount,currency,transaction_type,description,closing_balance,transaction_id,statement_date
                2026-05-31,2500,USD,transaction,Funding,2500,credit,2026-05-31
                2026-05-31,250,USD,deposit,Investor wire,2750,dep-1,2026-05-31
                """), StatementBuiltInProfiles.BankCsvV1ProfileId, db.Scenario.ExternalAccountId),
            ConnectorId = CsvStatementConnector.ConnectorId,
            TenantId = TenantId,
            CompanyId = CompanyId,
            AccountingScope = db.Scope
        };
        var preview = await services.Imports.PreviewReviewAsync(import, ct);
        var committed = await services.Imports.CommitAsync(import with { ReviewId = preview.ReviewId }, ct);
        await services.Intake.PublishAsync("deposit-review", committed, db.Scope, TenantId, CompanyId,
            "bank-operations", Institution, ["synthetic-statement"], ct);
        var reviews = new BankJournalReviewAdapter(services.Runs, services.Intake, chart, services.Queue, accounts, capital, banking);
        var adjustments = new ReconciliationBreakAdjustmentService(services.Queue, drafts, workbench.SaveAutomatedDraftAsync,
            reviewBank: reviews.ReviewProposalAsync, prepareSettlement: reviews.PrepareSettlementAsync);
        var item = (await services.Queue.GetAllAsync(AccessScope, ct: ct)).Single(row => row.SourceImportId == committed.RunId);
        var review = await reviews.ReviewAsync(item, ct);
        review.BlockedReason.Should().BeNull();
        var proposal = review.Proposal!;
        var option = proposal.Settlements!.Should().ContainSingle().Subject;
        decimal.Parse(option.OpenAmount, System.Globalization.CultureInfo.InvariantCulture).Should().Be(600m);

        var saved = await adjustments.PrepareAsync(AccessScope, new(item.BreakId, item.Version, proposal.AccountingDate, item.AccountingPeriodId!,
            proposal.Currency, proposal.CashAccountPath, option.OffsetAccountPath, "Wire reference checked.",
            ProposalFingerprint: proposal.Fingerprint, SettlementId: option.Id), "preparer", ct: ct);
        await PostAsync(saved.Draft);

        (await capital.GetCallAsync(scope, "call-1", ct))!.Lines.Single().OutstandingAmount.Should().Be(350m);
        (await banking.GetBankTransactionsAsync(ct: ct)).Should().ContainSingle();
        var renewed = (await db.CreateServices().Runs.RenewBankComparisonAsync(committed, db.Scope, "deposit-review", ct))!;
        renewed.RunId.Should().NotBe(committed.RunId);
        renewed.BreakCount.Should().Be(0, "the funding journal names this bank account and transaction");

        async Task PostAsync(ManualJournalEntryDraftDto draft)
        {
            draft.ValidationIssues.Should().NotContain(issue => issue.Severity == AccountingConfigurationValidationSeverityDto.Critical);
            var submitted = await workbench.SubmitApprovalAsync(new(draft.JournalEntryId, draft.FundProfileId, "preparer", draft.Version,
                Notes: "For review.", LedgerBookId: draft.LedgerBookId, TenantId: draft.TenantId, CompanyId: draft.CompanyId), ct);
            var approved = await ActAsync(submitted, JournalEntryLifecycleActionDto.Approve, "approval");
            (await ActAsync(approved, JournalEntryLifecycleActionDto.Post, "posting")).Status.Should().Be(ManualJournalEntryStatusDto.Posted);
        }

        async Task<ManualJournalEntryDraftDto> ActAsync(ManualJournalEntryDraftDto entry, JournalEntryLifecycleActionDto action, string evidence) =>
            (await workbench.ApplyLifecycleActionAsync(new(entry.JournalEntryId, entry.FundProfileId, action, "reviewer", entry.Version,
                Notes: "Reviewed evidence.", EvidenceLinks:
                [$"/api/workstation/evidence/subjects/accounting-record/{evidence}/tenant/{TenantId}/company/{CompanyId}/ledger-book/{entry.LedgerBookId:D}/{entry.PeriodId}"],
                LedgerBookId: entry.LedgerBookId, TenantId: entry.TenantId, CompanyId: entry.CompanyId), ct)).JournalEntry;
    }

    private static IAccountingConfigurationService CapitalChart(ScenarioDatabase db)
    {
        var service = Substitute.For<IAccountingConfigurationService>();
        var chart = new AccountingConfigurationWorkspaceDto(db.Scope.FundProfileId, db.Book.LedgerBookId,
            AccountingConfigurationStatusDto.Active, "active-v1", DateTimeOffset.UnixEpoch, [db.Book],
            [new("cash", "Assets:Cash", "Cash", "Asset"), new("calls", "Assets:Capital calls", "Capital Call Receivable", "Asset"),
             new("capital", "Equity:Capital", "Investor Capital", "Equity")],
            [], [], [], [], TenantId: TenantId, CompanyId: CompanyId);
        service.GetWorkspaceAsync(Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(chart);
        return service;
    }
}
