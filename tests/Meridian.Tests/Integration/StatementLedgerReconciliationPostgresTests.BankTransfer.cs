using System.Text;
using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.FundStructure;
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
    public async Task SavedTransfer_OnceApprovedAndPosted_IsMatchedByBothAccountsNextComparisons()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var db = await ScenarioDatabase.CreateAsync(ct, Bai2Scenario, bankEvidence: true);
        var services = db.CreateServices();
        using var target = new DurableLedgerPostingTarget(services.Journals);
        (await target.PostAsync(db.Journal(2500m, "credit"), ct)).WasAppended.Should().BeTrue();
        var accounts = new PostgresFundAccountService(db.BankStore!);
        var savings = Guid.NewGuid();
        const string savingsNumber = "0975319999";
        await accounts.CreateAccountAsync(new CreateAccountRequest(savings, AccountTypeDto.Bank, savingsNumber, "May reserve account", "USD",
            new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero), "bank-operations", FundId: db.FundId, EntityId: db.EntityId, Institution: Institution), ct);
        // The reserve account needs a posted entry of its own: an empty ledger cannot prove a movement is missing.
        (await target.PostAsync(db.Journal(40m, "opening", accountName: savings.ToString("D")), ct)).WasAppended.Should().BeTrue();
        await SyncAsync("operating", db.AccountId, Row("credit", -2500m), Row("out-1", 100m));
        await SyncAsync("reserve", savings, Row("opening", -40m), Row("in-1", -100m));
        var sent = await ImportAsync(db.AccountId, db.Scenario.ExternalAccountId, """
            2026-05-31,2500,USD,transaction,Funding,2500,credit,2026-05-31
            2026-05-31,-100,USD,transfer,To reserve,2400,out-1,2026-05-31
            """);
        var received = await ImportAsync(savings, savingsNumber, """
            2026-05-31,40,USD,transaction,Opening,40,opening,2026-05-31
            2026-05-31,100,USD,xfer,From operating,140,in-1,2026-05-31
            """);
        (sent.BreakCount, received.BreakCount).Should().Be((1, 1));
        var chart = BankFeeChart(db);
        var reviews = new BankJournalReviewAdapter(services.Runs, services.Intake, chart, services.Queue, accounts);
        var drafts = new InMemoryManualJournalEntryDraftStore();
        var workbench = new ManualJournalEntryWorkbenchService(drafts, chart, new InMemoryAccountingActionAuditStore(),
            journalStore: services.Journals, accountQueries: accounts);
        var adjustments = new ReconciliationBreakAdjustmentService(services.Queue, drafts, workbench.SaveAutomatedDraftAsync,
            reviewBank: reviews.ReviewProposalAsync);
        var inflow = (await services.Queue.GetAllAsync(AccessScope, ct: ct)).Single(item => item.SourceImportId == received.RunId);
        var review = await reviews.ReviewAsync(inflow, ct);
        review.BlockedReason.Should().BeNull();
        var proposal = review.Proposal!;
        proposal.Counterpart!.AccountName.Should().Be("May operating account");

        var draft = (await adjustments.PrepareAsync(AccessScope, new(inflow.BreakId, inflow.Version, proposal.AccountingDate,
            inflow.AccountingPeriodId!, proposal.Currency, proposal.CashAccountPath, proposal.OffsetAccountPaths.Single(),
            "Both statements reviewed.", EntityId: db.EntityId.ToString("D"), ProposalFingerprint: proposal.Fingerprint), "preparer", ct: ct)).Draft;
        var submitted = await workbench.SubmitApprovalAsync(new(draft.JournalEntryId, draft.FundProfileId, "preparer", draft.Version,
            Notes: "Transfer for review.", LedgerBookId: draft.LedgerBookId, TenantId: TenantId, CompanyId: CompanyId), ct);
        var approved = await ActAsync(submitted, JournalEntryLifecycleActionDto.Approve, "approval");
        (await ActAsync(approved, JournalEntryLifecycleActionDto.Post, "posting")).Status.Should().Be(ManualJournalEntryStatusDto.Posted);

        var restarted = db.CreateServices();
        foreach (var import in new[] { sent, received })
        {
            var renewed = (await restarted.Runs.RenewBankComparisonAsync(import, db.Scope, "bank-transfer-review", ct))!;
            renewed.RunId.Should().NotBe(import.RunId);
            renewed.BreakCount.Should().Be(0, "one journal records this account's side under this bank's own ID, type and dates");
            (await restarted.Runs.GetAsync(renewed.RunId, ct))!.BankReview!.MatchedMovements.Should().Be(2);
        }

        async Task SyncAsync(string key, Guid accountId, params PlaidTransactionDto[] rows)
        {
            var fake = Substitute.For<IPlaidClient>();
            fake.SyncTransactionsAsync(Arg.Any<PlaidClientCredentials>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(Page("one", added: rows.Select(row => row with { Date = PeriodEnd }).ToArray()));
            var sync = new FinancialSyncOrchestrator(db.BankStore!, accounts, fake);
            (await sync.ExecuteAsync(new(new(TenantId, CompanyId, "plaid", "connection-" + key, "sandbox", "item-" + key, "transactions"),
                    Guid.NewGuid(), "operator", "test", "v1", [new FinancialAccountBinding("bank", accountId, db.EntityId, "USD")]),
                new("synthetic", "synthetic", PlaidEnvironmentDto.Sandbox), "synthetic",
                _ => Task.FromResult<IDisposable>(new MemoryStream()), null, null, ct)).Status.Should().Be(FinancialSyncStatus.Completed);
        }

        async Task<StatementImportCommitResultDto> ImportAsync(Guid accountId, string externalId, string rows)
        {
            var csv = "transaction_date,amount,currency,transaction_type,description,closing_balance,transaction_id,statement_date\n" + rows;
            var request = db.Command().Import with
            {
                Document = new StatementSourceDocument($"bank-{externalId}.csv", Encoding.UTF8.GetBytes(csv),
                    StatementBuiltInProfiles.BankCsvV1ProfileId, externalId),
                ConnectorId = CsvStatementConnector.ConnectorId,
                FundAccountId = accountId.ToString("D"),
                ExternalAccountId = externalId,
                TenantId = TenantId,
                CompanyId = CompanyId,
                AccountingScope = db.Scope
            };
            var preview = await services.Imports.PreviewReviewAsync(request, ct);
            var committed = await services.Imports.CommitAsync(request with { ReviewId = preview.ReviewId }, ct);
            await services.Intake.PublishAsync("transfer-" + externalId, committed, db.Scope, TenantId, CompanyId,
                "bank-operations", Institution, ["synthetic-statement"], ct);
            return committed;
        }

        async Task<ManualJournalEntryDraftDto> ActAsync(ManualJournalEntryDraftDto entry, JournalEntryLifecycleActionDto action, string evidence) =>
            (await workbench.ApplyLifecycleActionAsync(new(entry.JournalEntryId, entry.FundProfileId, action, "reviewer", entry.Version,
                Notes: "Reviewed bank evidence.", EvidenceLinks:
                [$"/api/workstation/evidence/subjects/accounting-record/{evidence}/tenant/{TenantId}/company/{CompanyId}/ledger-book/{entry.LedgerBookId:D}/{entry.PeriodId}"],
                LedgerBookId: entry.LedgerBookId, TenantId: TenantId, CompanyId: CompanyId), ct)).JournalEntry;
    }
}
