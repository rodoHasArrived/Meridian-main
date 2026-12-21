using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.Ledger;
using Meridian.Tests.Storage.Reporting;

namespace Meridian.Tests.Integration;

public sealed partial class StatementLedgerReconciliationPostgresTests
{
    private static async Task SeedMatchingBankBookAsync(ScenarioDatabase database, Services services, CancellationToken ct)
    {
        await new PostgresFundAccountService(database.BankStore!).RecordBalanceSnapshotAsync(
            new(database.AccountId, PeriodEnd, "USD", 12345.67m, "internal close"), ct);
        using var target = new DurableLedgerPostingTarget(services.Journals);
        foreach (var entry in new[] { database.Journal(2500, Bai2Scenario.SplitExternalId),
                     database.Journal(-154.33m, Bai2Scenario.PairExternalId) })
            (await target.PostAsync(entry, ct)).WasAppended.Should().BeTrue();
    }

    [ReportingDatabaseFact]
    public async Task RecomparisonKeepsAcceptedRowsOnTheirOriginalReceiptUntilDisposition()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await ScenarioDatabase.CreateAsync(ct, Bai2Scenario, bankEvidence: true);
        var services = database.CreateServices();
        await SeedMatchingBankBookAsync(database, services, ct);
        var command = database.Command();
        var request = command.Import with
        {
            AccountingScope = database.Scope,
            TenantId = TenantId,
            CompanyId = CompanyId,
            AllowAcceptAsBreak = true
        };
        var review = await services.Imports.PreviewReviewAsync(request, ct);
        var row = review.Rows.First(r => r.CanAcceptAsBreak);
        var started = await services.Coordinator.StartAsync(command with
        {
            Import = request with
            {
                ReviewId = review.ReviewId,
                RowDispositions = [new(row.RowId, "AcceptAsBreak", "Investigate this bank classification.")]
            }
        }, ct);
        started.Workflow.Status.Should().Be(StatementReconciliationReportWorkflowStatusDto.AwaitingReconciliation,
            started.Workflow.FailureReason);
        var original = started.ImportResult!;
        var workflowId = started.Workflow.WorkflowId;
        var obligation = (await services.Queue.GetAllAsync(AccessScope, ct: ct)).Single();
        obligation.SourceType.Should().Be("statement-import-review");
        obligation.SourceImportId.Should().Be(original.RunId);
        // The replacement internal close is independent new evidence even at the same value.
        await new PostgresFundAccountService(database.BankStore!).RecordBalanceSnapshotAsync(
            new(database.AccountId, PeriodEnd, "USD", 12345.67m, "verified close"), ct);
        var restarted = database.CreateServices();
        var next = (await restarted.Coordinator.ResumeAsync(workflowId, TenantId, CompanyId, ct))!;
        next.Workflow.FailureReason.Should().BeNull();
        next.Workflow.Status.Should().Be(StatementReconciliationReportWorkflowStatusDto.AwaitingReconciliation);
        next.Workflow.RecoveryAction.Should().Contain(original.RunId);
        next.ImportResult!.RunId.Should().NotBe(original.RunId);
        next.ImportResult.EvidenceVaultIdentity!.SubjectId.Should().Be(next.ImportResult.RunId);
        next.Workflow.StatementRunId.Should().Be(next.ImportResult.RunId);
        var preserved = (await restarted.Queue.GetAllAsync(AccessScope, ct: ct)).Single();
        preserved.SourceImportId.Should().Be(original.RunId);
        preserved.BreakId.Should().Be(obligation.BreakId);

        await restarted.Queue.SaveAsync(preserved with
        {
            Status = ReconciliationBreakQueueStatus.Resolved,
            LifecycleState = ReconciliationCaseLifecycleState.Resolved,
            LastUpdatedAt = DateTimeOffset.UtcNow,
            BlockedOutputs = []
        }, ct);
        var resolved = (await database.CreateServices().Coordinator.ResumeAsync(workflowId, TenantId, CompanyId, ct))!;
        resolved.Workflow.Status.Should().Be(StatementReconciliationReportWorkflowStatusDto.Completed,
            resolved.Workflow.FailureReason ?? resolved.Workflow.RecoveryAction);
        resolved.ImportResult!.RunId.Should().Be(next.ImportResult.RunId);
        resolved.Workflow.EvidenceVaultIdentity!.SubjectId.Should().Be(next.ImportResult.RunId);
        (await restarted.Runs.ListImportsAsync(ct)).Should().HaveCount(2);
    }

    private sealed class FailAfterComparison(StatementRunWorkflowFaultPoint stop) : IStatementRunWorkflowFaultInjector
    {
        public string? InterruptedId { get; private set; }

        public Task OnPointAsync(StatementRunWorkflowFaultPoint point, string runId, CancellationToken ct = default)
        {
            if (point == stop && InterruptedId is null)
            {
                InterruptedId = runId;
                throw new IOException("Interrupted between a completed comparison and its report handoff.");
            }
            return Task.CompletedTask;
        }
    }

    [ReportingDatabaseFact]
    public Task RecomparisonRecoversInterruptedSuccessorBeforeNewerEvidenceAndPreventsAnAlternateWorkflowFork() =>
        VerifyInterruptedComparisonAsync(StatementRunWorkflowFaultPoint.CompletedCheckpointRetained);

    [ReportingDatabaseFact]
    public Task RecomparisonRecoversTheVerifiedArtifactBeforeTheMatchedCheckpointWhenBalancesChange() =>
        VerifyInterruptedComparisonAsync(StatementRunWorkflowFaultPoint.MatchArtifactVerified);

    [ReportingDatabaseFact]
    public Task RecomparisonRecoversThePendingComparisonEvenBeforeTheMatchArtifactIsWritten() =>
        VerifyInterruptedComparisonAsync(StatementRunWorkflowFaultPoint.PendingBankMatchRetained);

    private static async Task VerifyInterruptedComparisonAsync(StatementRunWorkflowFaultPoint stop)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await ScenarioDatabase.CreateAsync(ct, Bai2Scenario, bankEvidence: true);
        var accounts = new PostgresFundAccountService(database.BankStore!);
        var services = database.CreateServices();
        await SeedMatchingBankBookAsync(database, services, ct);
        var command = database.Command();
        var first = await services.Coordinator.StartAsync(command, ct);
        first.Workflow.Status.Should().Be(StatementReconciliationReportWorkflowStatusDto.Completed,
            first.Workflow.FailureReason);
        var workflowId = first.Workflow.WorkflowId;
        await accounts.RecordBalanceSnapshotAsync(new(database.AccountId, PeriodEnd, "USD", 12344m, "correction"), ct);
        var fault = new FailAfterComparison(stop);
        var interrupted = database.CreateServices(faultInjector: fault);
        var failed = (await interrupted.Coordinator.ResumeAsync(workflowId, TenantId, CompanyId, ct))!;
        failed.Workflow.Status.Should().Be(StatementReconciliationReportWorkflowStatusDto.Failed);
        fault.InterruptedId.Should().NotBeNull();
        var artifact = await services.Artifacts.GetAsync(fault.InterruptedId!, ct);
        var recovery = new FileStatementRunRecoveryRepository(database.Root);
        var pending = (await recovery.GetAsync(fault.InterruptedId!, ct))!;
        if (stop == StatementRunWorkflowFaultPoint.PendingBankMatchRetained)
            artifact.Should().BeNull();
        else
            artifact!.Breaks.Should().ContainSingle();
        if (stop != StatementRunWorkflowFaultPoint.CompletedCheckpointRetained)
        {
            pending.Stage.Should().Be(StatementRunRecoveryStage.Imported);
            pending.PendingBankMatch!.Breaks.Should().ContainSingle();
            pending.PendingBankMatch.BankEvidenceDigest.Should().NotBeNullOrEmpty();
            if (artifact is not null)
                pending.PendingBankMatch.BankEvidenceDigest.Should().Be(artifact.BankEvidenceDigest);
        }

        await accounts.RecordBalanceSnapshotAsync(new(database.AccountId, PeriodEnd, "USD", 12345.67m, "verified close"), ct);
        var restarted = database.CreateServices();
        var recovered = (await restarted.Coordinator.ResumeAsync(workflowId, TenantId, CompanyId, ct))!;
        recovered.Workflow.FailureReason.Should().BeNull();
        recovered.ImportResult!.RunId.Should().Be(fault.InterruptedId);
        recovered.Workflow.Status.Should().Be(StatementReconciliationReportWorkflowStatusDto.AwaitingReconciliation);
        var retained = (await restarted.Queue.GetAllAsync(AccessScope, ct: ct)).Single();
        retained.SourceImportId.Should().Be(fault.InterruptedId);

        var alias = await restarted.Coordinator.StartAsync(command with
        {
            Import = command.Import with { ConnectorId = null }
        }, ct);
        alias.Workflow.WorkflowId.Should().NotBe(workflowId);
        alias.ImportResult!.RunId.Should().Be(first.ImportResult!.RunId);
        alias.Workflow.Status.Should().Be(StatementReconciliationReportWorkflowStatusDto.AwaitingReconciliation,
            alias.Workflow.FailureReason);
        alias.Workflow.RecoveryAction.Should().Contain(workflowId);
        var other = (await restarted.Coordinator.ResumeAsync(alias.Workflow.WorkflowId, TenantId, CompanyId, ct))!;
        other.Workflow.RetainedArtifacts.Should().BeEmpty();
        (await restarted.Runs.ListImportsAsync(ct)).Should().HaveCount(2);

        var latest = (await restarted.Coordinator.ResumeAsync(workflowId, TenantId, CompanyId, ct))!;
        latest.ImportResult!.RunId.Should().NotBe(fault.InterruptedId);
        latest.ImportResult.BreakCount.Should().Be(0);
        latest.Workflow.Status.Should().Be(StatementReconciliationReportWorkflowStatusDto.AwaitingReconciliation);
        latest.Workflow.RecoveryAction.Should().Contain(fault.InterruptedId);
        (await restarted.Runs.ListImportsAsync(ct)).Should().HaveCount(3);
        var completed = (await recovery.GetAsync(fault.InterruptedId!, ct))!;
        completed.Stage.Should().Be(StatementRunRecoveryStage.Completed);
        completed.PendingBankMatch.Should().BeNull();
        completed.MatchArtifact.Should().Be(pending.MatchArtifact);
        (await restarted.Runs.GetAsync(fault.InterruptedId!, ct))!.MatchArtifactSha256.Should().Be(completed.MatchArtifact!.Sha256);
    }
}
