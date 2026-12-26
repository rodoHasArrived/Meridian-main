using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Storage.Reconciliation;
using Meridian.Domain.Reconciliation;
using Meridian.Ui.Shared.Evidence;
using Meridian.Ui.Shared.Services;
using NSubstitute;

namespace Meridian.Tests.Reconciliation.Connectors;

public sealed partial class FinancialImportBatchTests
{
    [Fact]
    public async Task RealReportWorkflowPreservesTheBatchManifestAndClosesTheOperationsHandoff()
    {
        var runs = CreateRuns();
        var imports = Connectors(store: new FileFinancialImportStore(_root), runs: runs);
        var retention = Substitute.For<IStatementImportEvidenceRetainer>();
        retention.RetainAsync(Arg.Any<StatementImportCommitResultDto>(), Arg.Any<StatementImportEvidenceBridgeRequest>(),
            Arg.Any<CancellationToken>()).Returns(call =>
        {
            var result = call.Arg<StatementImportCommitResultDto>();
            return result with
            {
                EvidenceVaultIdentity = new EvidenceVaultIdentityDto("batch-vault", "statement-run", result.RunId,
                    "evidence/manifest.json", "/api/workstation/evidence/batch-vault", DateTimeOffset.UtcNow, new string('a', 64), 1, "File")
            };
        });
        var intake = Substitute.For<IStatementReconciliationIntakeAuthority>();
        var scope = _subject.Authorization().AccountingScope;
        var operations = Guid.NewGuid();
        var handoff = new StatementCloseHandoffDto(_subject.Scope.FundAccountId!.Value, Guid.Parse(_subject.Scope.EntityId!), 5);
        intake.ResolveAccountingScopeAsync(Arg.Any<StatementReconciliationIntakeScopeRequest>(), Arg.Any<CancellationToken>())
            .Returns(scope);
        intake.PublishAsync(Arg.Any<string>(), Arg.Any<StatementImportCommitResultDto>(), scope, "alpha", "finance",
            "supervisor", _subject.Institution, Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new StatementReconciliationIntakeReceipt(scope, operations, 0, []) { CloseHandoff = handoff });
        var workflow = new StatementReconciliationReportWorkflowService(imports, retention, runs, _root, null, null, intake);
        var adapter = new StatementReconciliationReportFetchIngestionAuthority(workflow, intake);
        _authority.Ingestion = adapter.IngestAsync;
        var accepted = await Publish(await FeeBatch(4));
        accepted.Receipt!.OperationsWorkflowId.Should().Be(operations);
        accepted.Receipt.CloseHandoff.Should().Be(handoff);
        var run = await runs.GetAsync(accepted.Receipt.RunId);
        run!.Import.AccountingScope.Should().Be(scope);
        (await workflow.GetAsync(accepted.Receipt.ReportingWorkflowId!, "alpha", "finance"))!.OperationsWorkflowId.Should().Be(operations);
    }

    private readonly List<StatementImportCommitRequest> _attempts = [];
    private async Task<StatementImportCommitResultDto> Commit(StatementFetchIngestionCommand command, CancellationToken ct)
    {
        var service = Connectors(store: new FileFinancialImportStore(_root));
        var request = new StatementImportCommitRequest(command.Document, command.ConnectorId, command.SourceKind,
            command.SourceInstitution, command.FundAccountId, command.ExternalAccountId, command.PeriodStart,
            command.PeriodEnd, command.ToleranceProfileId, command.ImportedBy)
        {
            TenantId = command.TenantId,
            CompanyId = command.CompanyId,
            AccountingScope = command.AccountingScope,
            ReportWorkflowId = "test-report"
        };
        _attempts.Add(request);
        await service.ValidateRetentionScopeAsync(request, ct);
        var result = await service.CommitAsync(request, ct);
        var scope = command.AccountingScope;
        return result with
        {
            StatementReconciliationReportWorkflowId = "test-report",
            OperationsWorkflowId = Guid.NewGuid(),
            ReconciliationRoute = "/accounting/reconciliation",
            AccountingScope = new(scope.FundProfileId, scope.LedgerBookId, scope.AccountingPeriodId, scope.AsOfDate)
        };
    }

    private async Task<FinancialImportBatch> FeeBatch(int fee, Guid? supersedes = null)
    {
        var service = OpenBatch();
        var batch = await service.CreateAsync(_subject, Guid.NewGuid(), supersedes, "operator");
        var staged = await Stage(service, batch, Csv($"FUND-A,,0,0,-{fee},fee,2026-06-11,USD,FEE1"));
        return await Validate(service, staged, [Cash(100 - fee, 1)]);
    }

    private Task<FinancialImportBatch> Publish(FinancialImportBatch batch, string actor = "supervisor") =>
        OpenBatch().PublishAsync(batch.Subject, batch.BatchId, batch.Version, actor);

    [Fact]
    public async Task RecoveryAfterRunCreationReusesOneSelectionAndTheSameStatementWorkflow()
    {
        var store = new FileFinancialImportStore(_root);
        var reader = new FinancialImportReader(store);
        var batch = await FeeBatch(3);
        string? committed = null;
        _authority.Ingestion = async (command, ct) =>
        {
            committed = (await Commit(command, ct)).RunId;
            throw new IOException("Lost response");
        };
        await Assert.ThrowsAsync<IOException>(() => Publish(batch));
        (await reader.ReadAcceptedAsync("alpha", "finance", _subject.Scope)).Should().BeEmpty();
        var interrupted = (await FinancialImportBatchService.ReadAsync(store, _subject.AccountKey, default)).Batches.Single();
        interrupted.Status.Should().Be(FinancialBatchStatus.Interrupted);
        _authority.Ingestion = Commit;
        var accepted = await Publish(interrupted, "another-operator");
        accepted.Status.Should().Be(FinancialBatchStatus.Accepted);
        accepted.Receipt!.RunId.Should().Be(committed);
        (await Publish(interrupted)).Receipt.Should().Be(accepted.Receipt);
        _attempts.Count.Should().Be(2);
        _attempts[0].Document.Content.ToArray().Should().Equal(_attempts[1].Document.Content.ToArray());
        _attempts[0].ImportedBy.Should().Be(_attempts[1].ImportedBy);
        var activity = await reader.ReadAcceptedAsync("ALPHA", "finance", _subject.Scope);
        activity.Should().ContainSingle().Which.Record.CashAmount.Should().Be(-3);
        (await reader.EvaluateAsync(_subject.Scope, "alpha", "finance", default))!.Status.Should().Be("Ready");

        var service = Connectors(store: store);
        var request = _attempts[0];
        await Assert.ThrowsAsync<InvalidDataException>(() => service.CommitAsync(request with { TenantId = "other" }));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.CommitAsync(request with { PeriodEnd = June(27) }));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.CommitAsync(request with
        {
            Document = request.Document with { Content = "{}"u8.ToArray() }
        }));
        await File.WriteAllTextAsync(Path.Combine(_root, "reconciliation", "financial-imports", _subject.AccountKey,
            batch.Segments[0].SourceDigest), "changed");
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.EvaluateAsync(_subject.Scope, "alpha", "finance", default));
    }

    [Fact]
    public async Task AcceptedReplacementKeepsProviderIdentityAndOnlyChangesCurrentEconomicsAfterExplicitApproval()
    {
        _authority.Ingestion = Commit;
        var reader = new FinancialImportReader(new FileFinancialImportStore(_root));
        var first = await Publish(await FeeBatch(2));
        var original = (await reader.ReadAcceptedAsync("alpha", "finance", _subject.Scope)).Single();
        var exact = await Publish(await FeeBatch(2, first.BatchId));
        exact.Receipt.Should().Be(first.Receipt);
        _attempts.Should().ContainSingle();
        var changed = await FeeBatch(3, exact.BatchId);
        changed.Status.Should().Be(FinancialBatchStatus.NeedsAttention);
        var finding = changed.Assessment!.Findings.Single(f => f.Code == "Correction");
        finding.Prior!.CashAmount.Should().Be(-2m);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Publish(changed));
        var validated = await Validate(OpenBatch(), changed, [Cash(97, 1)],
            new FinancialRowDecision(finding.CandidateId!, "UseIncoming", "Corrected invoice"));
        var corrected = await Publish(validated);
        corrected.Assessment!.Corrections.Should().Be(1);
        var revised = (await reader.ReadAcceptedAsync("alpha", "finance", _subject.Scope)).Single();
        revised.Record.CashAmount.Should().Be(-3m);
        revised.EconomicId.Should().Be(original.EconomicId);
        revised.RevisionId.Should().NotBe(original.RevisionId);
        revised.RunId.Should().NotBe(original.RunId);
    }

    [Fact]
    public async Task RevokedAuthorityOrConcurrentApprovalsCannotCreateTwoRuns()
    {
        var batch = await FeeBatch(5);
        _authority.Ingestion = Commit;
        _authority.Bound = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Publish(batch));
        _authority.Bound = true;
        async Task<string?> Attempt()
        {
            try
            {
                return (await Publish(batch)).Receipt?.RunId;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
        var ids = await Task.WhenAll(Attempt(), Attempt());
        ids.OfType<string>().Distinct().Should().ContainSingle();
        _attempts.Should().ContainSingle();
    }
}
