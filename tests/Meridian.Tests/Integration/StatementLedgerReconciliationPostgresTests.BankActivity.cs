using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Plaid;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.FundAccounts;
using Meridian.Storage.Ledger;
using Meridian.Tests.Storage.Reporting;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.DataProtection;
using NSubstitute;
using static Meridian.Tests.Contracts.FinancialSyncFixtures;

namespace Meridian.Tests.Integration;

public sealed partial class StatementLedgerReconciliationPostgresTests
{
    private sealed class BankCaller : IFundScopeTenantAccessor
    {
        public string ResolveCallerTenant() => TenantId;
    }

    private static PostgresFundAccountStore CreateBankStore(FundAccountStoreOptions options) =>
        new(options, new BankCaller(), TenantScopeEnforcementOptions.FailClosed,
            new FinancialCursorProtector(new EphemeralDataProtectionProvider()));

    [ReportingDatabaseFact]
    public async Task RetryingAfterAMissingBankProjectionResumesTheSamePublishedStatement()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await ScenarioDatabase.CreateAsync(ct, Bai2Scenario, bankEvidence: true);
        var unavailable = Substitute.For<IBankReconciliationStore>();
        var interrupted = database.CreateServices(unavailable);
        var request = database.Command().Import with
        {
            AccountingScope = database.Scope,
            TenantId = TenantId,
            CompanyId = CompanyId
        };
        var initial = () => interrupted.Imports.CommitAsync(request, ct);
        await initial.Should().ThrowAsync<InvalidDataException>().WithMessage("*bank receipt*");
        var canonical = (await interrupted.Runs.ListImportsAsync(ct)).Single();
        (await interrupted.Artifacts.GetAsync(canonical.ImportId, ct)).Should().BeNull();
        var incomplete = (await interrupted.Feed.ListStatementRunsAsync(AccessScope, ct)).Single();
        incomplete.Status.Should().Be(StatementRunStatus.ReviewRequired);
        incomplete.BankReview!.Current.Should().BeFalse();

        var restarted = database.CreateServices();
        var retried = await restarted.Imports.CommitAsync(request, ct);
        retried.Duplicate.Should().BeTrue();
        retried.RunId.Should().Be(canonical.ImportId);
        var completed = (await restarted.Runs.GetAsync(retried.RunId, ct))!;
        completed.MatchArtifactSha256.Should().NotBeNull();
        completed.BankStatementReceiptId.Should().Be(retried.StatementPublication!.ReceiptId);
        completed.BankActivityCurrent.Should().BeFalse("bank evidence cannot substitute for the missing ledger");
        completed.Breaks.Should().NotBeEmpty();
        var replay = await restarted.Imports.CommitAsync(request, ct);
        replay.StatementPublication!.ReceiptId.Should().Be(retried.StatementPublication.ReceiptId);
        (await restarted.Runs.ListImportsAsync(ct)).Should().ContainSingle();
        (await restarted.Runs.GetAsync(retried.RunId, ct))!.MatchArtifactSha256.Should().Be(completed.MatchArtifactSha256);
    }

    [ReportingDatabaseFact]
    public async Task ResumeAfterLateJournalRetainsSuccessorAndEarlierCaseworkStillBlocksPublication()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await ScenarioDatabase.CreateAsync(ct, Bai2Scenario, bankEvidence: true);
        var services = database.CreateServices();
        await new PostgresFundAccountService(database.BankStore!).RecordBalanceSnapshotAsync(
            new(database.AccountId, PeriodEnd, "USD", 12345.67m, "internal close"), ct);
        var first = await services.Coordinator.StartAsync(database.Command(), ct);
        var prior = first.ImportResult!;
        prior.BreakCount.Should().Be(2);
        var before = (await services.Runs.GetAsync(prior.RunId, ct))!;
        before.BankActivityCurrent.Should().BeFalse();
        var queue = await services.Queue.GetAllAsync(AccessScope, ct: ct);
        queue.Should().HaveCount(2);
        using var target = new DurableLedgerPostingTarget(services.Journals);
        foreach (var entry in new[] { database.Journal(2500, Bai2Scenario.SplitExternalId),
                     database.Journal(-154.33m, Bai2Scenario.PairExternalId) })
            (await target.PostAsync(entry, ct)).WasAppended.Should().BeTrue();

        var restarted = database.CreateServices();
        var renewal = (await restarted.Coordinator.ResumeAsync(first.Workflow.WorkflowId, TenantId, CompanyId, ct))!;
        renewal.Workflow.FailureReason.Should().BeNull();
        var successor = renewal.ImportResult!;
        successor.StatementPublication!.ReceiptId.Should().Be(prior.StatementPublication!.ReceiptId);
        successor.RunId.Should().NotBe(prior.RunId);
        successor.BreakCount.Should().Be(0);
        var current = (await restarted.Runs.GetAsync(successor.RunId, ct))!;
        current.Import.PriorBankRunId.Should().Be(prior.RunId);
        current.BankActivityCurrent.Should().BeTrue();
        current.BankReview!.MatchedMovements.Should().Be(2);
        current.BankReview.CorroboratedMovements.Should().Be(0);
        renewal.Workflow.Status.Should().Be(StatementReconciliationReportWorkflowStatusDto.AwaitingReconciliation);
        renewal.Workflow.RecoveryAction.Should().Contain(prior.RunId);
        renewal.Workflow.RetainedArtifacts.Should().BeEmpty();
        (await restarted.Runs.GetAsync(prior.RunId, ct))!.MatchArtifactSha256.Should().Be(before.MatchArtifactSha256);
        (await restarted.Queue.GetAllAsync(AccessScope, ct: ct)).Select(item => item.BreakId)
            .Should().BeEquivalentTo(queue.Select(item => item.BreakId));
        var replay = await database.CreateServices().Coordinator.ResumeAsync(first.Workflow.WorkflowId, TenantId, CompanyId, ct);
        replay!.ImportResult!.RunId.Should().Be(successor.RunId);
        (await restarted.Runs.ListImportsAsync(ct)).Should().HaveCount(2);
    }

    [ReportingDatabaseFact]
    public async Task BankStatementAndPostedActivityCorroborateLedgerOnceAndCorrectionBlocksReportOnRestart()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await ScenarioDatabase.CreateAsync(ct, Bai2Scenario, bankEvidence: true);
        var services = database.CreateServices();
        var bank = database.BankStore!;
        var scope = new FinancialSyncScope(TenantId, CompanyId, "plaid", "connection", "sandbox", "item", "transactions");
        var account = new FinancialAccountBinding("bank", database.AccountId, database.EntityId, "USD");

        async Task<FinancialSyncRun> Sync(PlaidTransactionsSyncResult page)
        {
            var fake = Substitute.For<IPlaidClient>();
            fake.SyncTransactionsAsync(Arg.Any<PlaidClientCredentials>(), Arg.Any<string>(), Arg.Any<string?>(),
                Arg.Any<CancellationToken>()).Returns(page);
            var sync = new FinancialSyncOrchestrator(bank, new PostgresFundAccountService(bank), fake);
            var run = await sync.ExecuteAsync(new(scope, Guid.NewGuid(), "operator", "test", "v1", [account]),
                new("synthetic", "synthetic", PlaidEnvironmentDto.Sandbox), "synthetic",
                _ => Task.FromResult<IDisposable>(new MemoryStream()), null, null, ct);
            run.Status.Should().Be(FinancialSyncStatus.Completed);
            return run;
        }

        var first = await Sync(Page("one", added:
        [
            Row("first-leg", -1500) with { Date = PeriodEnd },
            Row("second-leg", -1000) with { Date = PeriodEnd },
            Row(Bai2Scenario.PairExternalId, 154.33m) with { Date = PeriodEnd },
            Row("authorization", -2500, pending: true) with { Date = PeriodEnd }
        ]));
        using var target = new DurableLedgerPostingTarget(services.Journals);
        foreach (var journal in new[] { database.Journal(1500), database.Journal(1000),
                     database.Journal(-154.33m, Bai2Scenario.PairExternalId) })
            (await target.PostAsync(journal, ct)).WasAppended.Should().BeTrue();

        await new PostgresFundAccountService(bank).RecordBalanceSnapshotAsync(
            new(database.AccountId, PeriodEnd, "USD", 12345.67m, "internal close"), ct);
        var command = database.Command();
        var started = await services.Coordinator.StartAsync(command, ct);
        started.Workflow.Status.Should().Be(StatementReconciliationReportWorkflowStatusDto.Completed,
            started.Workflow.FailureReason);
        var report = started.Workflow.RetainedArtifacts.First();
        var workflow = started.Workflow.WorkflowId;
        (await services.Coordinator.DownloadArtifactAsync(workflow, report.ArtifactId, TenantId, CompanyId, ct))
            .Should().NotBeNull();
        var committed = started.ImportResult!;
        committed.StatementPublication!.ReceiptId.Should().NotBeNull();
        var run = (await services.Runs.GetAsync(committed.RunId, ct))!;
        run.BankActivityCurrent.Should().BeTrue();
        run.BankStatementReceiptId.Should().Be(committed.StatementPublication.ReceiptId);
        var match = (await services.Artifacts.GetAsync(committed.RunId, ct))!;
        var proof = match.MatchGroupAllocations!.Values.Select(m => m.BankActivity).OfType<Meridian.Contracts.Reconciliation.BankActivityMatchEvidence>().ToArray();
        proof.Should().HaveCount(2);
        proof.Single(m => m.Rule == "bank-split-v1").Feed.Should().HaveCount(2);
        decimal.Parse(proof.Single(m => m.Rule == "bank-transaction-id-v1").Feed.Single().Amount,
            System.Globalization.CultureInfo.InvariantCulture).Should().Be(-154.33m);
        proof.SelectMany(m => m.Feed).Should().HaveCount(3).And.OnlyContain(m => m.ReceiptId == first.ReceiptId);
        proof.SelectMany(m => m.LedgerEntryIds).Should().HaveCount(3).And.OnlyHaveUniqueItems();
        var summary = (await services.Feed.ListStatementRunsAsync(AccessScope, ct)).Single();
        summary.BankReview!.CorroboratedMovements.Should().Be(2);
        var unclassified = summary.BankReview.Categories!.Single();
        unclassified.Category.Should().Be("Unclassified", "BAI2 generic transaction rows give no supported category");
        unclassified.Movements.Should().Be(2);
        unclassified.ReviewRequired.Should().Be(2);
        proof.SelectMany(p => p.Classifications!).Select(m => m.LineId)
            .Should().BeEquivalentTo(proof.SelectMany(p => p.StatementLineIds));
        summary.PositionMatches.Should().Be(0);
        summary.TransactionMatches.Should().Be(2);
        var initialHash = run.MatchArtifactSha256;

        await Sync(Page("two", modified: [Row("second-leg", -900) with { Date = PeriodEnd }]));
        var restarted = database.CreateServices();
        var retained = (await restarted.Runs.GetAsync(committed.RunId, ct))!;
        retained.BankActivityCurrent.Should().BeFalse();
        retained.MatchArtifactSha256.Should().Be(initialHash);
        retained.BankEvidenceDigest.Should().Be(run.BankEvidenceDigest);
        var stale = (await restarted.Feed.ListStatementRunsAsync(AccessScope, ct)).Single();
        stale.BankReview!.Current.Should().BeFalse();
        stale.BankReview.ReportWorkflowId.Should().Be(workflow);
        stale.Status.Should().Be(StatementRunStatus.ReviewRequired);
        (await restarted.Coordinator.DownloadArtifactAsync(workflow, report.ArtifactId, TenantId, CompanyId, ct))
            .Should().BeNull();
        var replay = await restarted.Coordinator.StartAsync(command, ct);
        replay.Workflow.Status.Should().Be(StatementReconciliationReportWorkflowStatusDto.AwaitingReconciliation);
        replay.Workflow.RecoveryAction.Should().Contain("Bank reconciliation");
        replay.ImportResult!.StatementPublication!.ReceiptId.Should().Be(committed.StatementPublication.ReceiptId);
        (await restarted.Runs.PreviewMatchingAsync(retained, ct))!.AgreesWithRetainedRun.Should().BeFalse();

        var corrected = await Sync(Page("three", modified: [Row("second-leg", -1000) with { Date = PeriodEnd }]));
        var renewed = (await restarted.Coordinator.ResumeAsync(workflow, TenantId, CompanyId, ct))!;
        renewed.Workflow.Status.Should().Be(StatementReconciliationReportWorkflowStatusDto.Completed,
            renewed.Workflow.FailureReason ?? renewed.Workflow.RecoveryAction);
        renewed.Workflow.ArtifactHistory.Should().ContainSingle();
        renewed.Workflow.ArtifactGeneration.Should().Be(started.Workflow.ArtifactGeneration + 1);
        renewed.ImportResult!.RunId.Should().NotBe(committed.RunId);
        (await restarted.Runs.GetAsync(renewed.ImportResult.RunId, ct))!.BankReview!.ReportWorkflowId.Should().Be(workflow);
        renewed.ImportResult.StatementPublication!.ReceiptId.Should().Be(committed.StatementPublication.ReceiptId);
        var successor = (await restarted.Artifacts.GetAsync(renewed.ImportResult.RunId, ct))!;
        successor.MatchGroupAllocations!.Values.SelectMany(item => item.BankActivity?.Feed ?? [])
            .Should().Contain(row => row.ReceiptId == corrected.ReceiptId && row.Revision == 3);
        var resumed = (await database.CreateServices().Coordinator.ResumeAsync(workflow, TenantId, CompanyId, ct))!;
        resumed.ImportResult!.RunId.Should().Be(renewed.ImportResult.RunId);
        resumed.Workflow.ArtifactGeneration.Should().Be(renewed.Workflow.ArtifactGeneration);
        (await restarted.Runs.ListImportsAsync(ct)).Should().HaveCount(2);
        (await restarted.Runs.GetAsync(committed.RunId, ct))!.MatchArtifactSha256.Should().Be(initialHash);
        (await restarted.Coordinator.DownloadArtifactAsync(workflow, resumed.Workflow.RetainedArtifacts.First().ArtifactId,
            TenantId, CompanyId, ct)).Should().NotBeNull();
    }
}
