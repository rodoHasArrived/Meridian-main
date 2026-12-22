using System.Text;
using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Plaid;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.Ledger;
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
        var item = await PublishMissingFeeAsync(db, services, ct);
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

    private static async Task<Meridian.Contracts.Workstation.ReconciliationBreakQueueItem> PublishMissingFeeAsync(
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
        return items.Single(i => i.StatementEvidence?.Match.BankActivity?.Classifications?.SingleOrDefault()?.Category == "Bank fee");
    }
}
